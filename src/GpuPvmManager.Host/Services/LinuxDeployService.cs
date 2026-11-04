using System.Security.Cryptography;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>Finds and downloads Linux installers, and prepares what a VM needs to install one by itself.</summary>
public sealed class LinuxDeployService(PowerShellRunner runner, DownloadService downloads, AppPaths paths, ILogger<LinuxDeployService> log)
{
    private const string SeedFile = "seed.iso";
    private const string PatchedFile = "install.iso";
    private const string UsedIsoNote = "install-iso.txt";

    /// <summary>The current release of each distribution. One feed being down doesn't hide the others.</summary>
    public async Task<IReadOnlyList<DistroImage>> GetCatalogAsync(CancellationToken ct = default)
    {
        Task<DistroImage>[] lookups =
        [
            Ubuntu(ct),
            Debian(ct),
            Fedora(ct),
            OpenSuse(ct),
        ];
        await Task.WhenAll(lookups.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
        foreach (var failed in lookups.Where(t => t.IsFaulted))
            log.LogWarning(failed.Exception, "A distribution's release feed couldn't be read");
        return lookups.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList();
    }

    private async Task<DistroImage> Ubuntu(CancellationToken ct)
    {
        var series = DistroCatalog.UbuntuSeries(await downloads.GetStringAsync(DistroCatalog.UbuntuFeed, ct: ct).ConfigureAwait(false));
        return DistroCatalog.Ubuntu(series, await downloads.GetStringAsync($"https://releases.ubuntu.com/{series}/SHA256SUMS", ct: ct).ConfigureAwait(false));
    }

    private async Task<DistroImage> Debian(CancellationToken ct) =>
        DistroCatalog.Debian(await downloads.GetStringAsync(DistroCatalog.DebianBase + "SHA256SUMS", ct: ct).ConfigureAwait(false));

    private async Task<DistroImage> Fedora(CancellationToken ct) =>
        DistroCatalog.Fedora(await downloads.GetStringAsync(DistroCatalog.FedoraFeed, ct: ct).ConfigureAwait(false));

    private async Task<DistroImage> OpenSuse(CancellationToken ct) =>
        DistroCatalog.OpenSuse(await downloads.GetStringAsync(DistroCatalog.OpenSuseIso + ".sha256", ct: ct).ConfigureAwait(false));

    /// <summary>Downloads an installer, or reuses an earlier download, and checks it against the publisher's checksum.</summary>
    public async Task<string> DownloadAsync(DistroImage image, IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        var bytes = new Progress<DownloadProgress>(p => progress?.Report(new ScriptProgress(p.Percent * 8 / 10, $"Downloading {image.Name}: {p.Percent}%")));
        var path = await downloads.DownloadAsync(image.Url, image.FileName, null, bytes, ct).ConfigureAwait(false);
        progress?.Report(new ScriptProgress(80, $"Checking {image.Name}"));
        await using var f = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false));
        await f.DisposeAsync().ConfigureAwait(false);
        if (sha == image.Sha256) return path;
        File.Delete(path);
        throw new InvalidOperationException($"{image.FileName} doesn't match its published checksum, so it was deleted. Try again.");
    }

    public static Task<LinuxIsoInfo> InspectAsync(string isoPath, CancellationToken ct = default) => Task.Run(() =>
    {
        using var f = File.OpenRead(isoPath);
        return LinuxIsoDetector.Detect(IsoImage.Open(f));
    }, ct);

    public string WorkFolder(Guid operationId) => Path.Combine(paths.Downloads, $"install-{operationId:N}");

    /// <summary>
    /// Writes the seed ISO and, for installers that need boot options, a patched copy of the ISO. The original
    /// is never changed. The seed holds a password hash, never the password; the folder is deleted after the install.
    /// </summary>
    public async Task PrepareAsync(string folder, string isoPath, LinuxAccount account, bool hasNetwork,
        IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var (info, menu) = await Task.Run(() =>
        {
            using var f = File.OpenRead(isoPath);
            var iso = IsoImage.Open(f);
            var found = LinuxIsoDetector.Detect(iso);
            return (found, LinuxAutoinstall.MenuPath(found.Installer) is { } p ? iso.ReadText(p) ?? "" : "");
        }, ct).ConfigureAwait(false);
        var plan = LinuxAutoinstall.Build(info, account, menu);
        if (plan.NeedsNetwork && !hasNetwork)
            throw new InvalidOperationException($"{info.Name} downloads packages while it installs. Connect the virtual machine to a virtual switch with internet access.");

        await File.WriteAllBytesAsync(Path.Combine(folder, SeedFile), SeedIso.Build(plan.SeedLabel, plan.SeedFiles), ct).ConfigureAwait(false);

        var used = isoPath;
        if (plan.MenuPath is not null)
        {
            used = Path.Combine(folder, PatchedFile);
            await CopyAsync(isoPath, used, progress, ct).ConfigureAwait(false);
            await Task.Run(() =>
            {
                using var f = new FileStream(used, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                IsoBootPatcher.Patch(f, plan.MenuPath, plan.Menu!);
            }, ct).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(Path.Combine(folder, UsedIsoNote), used, ct).ConfigureAwait(false);
    }

    private static async Task CopyAsync(string from, string to, IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        await using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        await using var dst = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
        var buffer = new byte[1 << 20];
        long done = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            done += n;
            if ((done & ((1 << 28) - 1)) == 0) progress?.Report(new ScriptProgress(85 + (int)(done * 15 / src.Length), "Preparing the installer"));
        }
    }

    /// <summary>A manual install: the ISO goes straight in the DVD drive.</summary>
    public void RecordIso(string folder, string isoPath)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, UsedIsoNote), isoPath);
    }

    public string InstallIso(string folder) => File.ReadAllText(Path.Combine(folder, UsedIsoNote)).Trim();

    public Task AttachSeedAsync(Guid vmId, string folder, CancellationToken ct) =>
        runner.RunRawAsync(ScriptNames.SetVmInstallMedia, new
        {
            action = "attachSeed",
            vmId = vmId.ToString(),
            seedPath = Path.Combine(folder, SeedFile),
        }, ScriptAccess.Write, ct: ct);

    /// <summary>Removes the installers, boots from the disk, and refuses if the disk came back empty.</summary>
    public Task FinishAsync(Guid vmId, string folder, CancellationToken ct) =>
        runner.RunRawAsync(ScriptNames.SetVmInstallMedia, new
        {
            action = "finish",
            vmId = vmId.ToString(),
            folder,
        }, ScriptAccess.Write, ct: ct);
}
