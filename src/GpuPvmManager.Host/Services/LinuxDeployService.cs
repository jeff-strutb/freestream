using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>Finds and downloads Linux installers, and prepares what a VM needs to install one by itself.</summary>
public sealed class LinuxDeployService(PowerShellRunner runner, DownloadService downloads, AppPaths paths, ILogger<LinuxDeployService> log)
{
    private const string SeedFile = "seed.iso";
    private const string PatchedFile = "install.iso";
    private const string UsedIsoNote = "install-iso.txt";
    private const string SizeNote = "install-size.txt";

    /// <summary>The current release of each distribution. One feed being down doesn't hide the others.</summary>
    public async Task<IReadOnlyList<DistroImage>> GetCatalogAsync(CancellationToken ct = default)
    {
        Task<IReadOnlyList<DistroImage>>[] lookups =
        [
            Ubuntu(ct),
            One(Debian(ct)),
            Fedora(ct),
            One(OpenSuse(ct)),
        ];
        await Task.WhenAll(lookups.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default))).ConfigureAwait(false);
        foreach (var failed in lookups.Where(t => t.IsFaulted))
            log.LogWarning(failed.Exception, "A distribution's release feed couldn't be read");
        return lookups.Where(t => t.IsCompletedSuccessfully).SelectMany(t => t.Result).ToList();
    }

    private static async Task<IReadOnlyList<DistroImage>> One(Task<DistroImage> image) => [await image.ConfigureAwait(false)];

    private async Task<IReadOnlyList<DistroImage>> Ubuntu(CancellationToken ct)
    {
        var series = DistroCatalog.UbuntuSeries(await downloads.GetStringAsync(DistroCatalog.UbuntuFeed, ct: ct).ConfigureAwait(false));
        var sums = await downloads.GetStringAsync($"https://releases.ubuntu.com/{series}/SHA256SUMS", ct: ct).ConfigureAwait(false);
        return [DistroCatalog.UbuntuDesktop(series, sums), DistroCatalog.UbuntuServer(series, sums)];
    }

    private async Task<DistroImage> Debian(CancellationToken ct) =>
        DistroCatalog.Debian(await downloads.GetStringAsync(DistroCatalog.DebianBase + "SHA256SUMS", ct: ct).ConfigureAwait(false));

    private async Task<IReadOnlyList<DistroImage>> Fedora(CancellationToken ct) =>
        DistroCatalog.Fedora(await downloads.GetStringAsync(DistroCatalog.FedoraFeed, ct: ct).ConfigureAwait(false));

    private async Task<DistroImage> OpenSuse(CancellationToken ct) =>
        DistroCatalog.OpenSuse(await downloads.GetStringAsync(DistroCatalog.OpenSuseIso + ".sha256", ct: ct).ConfigureAwait(false));

    /// <summary>Downloads an installer, or reuses an earlier download, and checks it against the publisher's checksum.</summary>
    public async Task<string> DownloadAsync(DistroImage image, string folder, IProgress<ScriptProgress>? progress, CancellationToken ct)
    {
        var bytes = new Progress<DownloadProgress>(p => progress?.Report(new ScriptProgress(p.Percent * 8 / 10, $"Downloading {image.Name}: {p.Percent}%")));
        var path = await downloads.DownloadAsync(image.Url, image.FileName, null, bytes, ct, folder).ConfigureAwait(false);
        progress?.Report(new ScriptProgress(80, $"Checking {image.Name}"));
        await using var f = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false));
        await f.DisposeAsync().ConfigureAwait(false);
        if (sha == image.Sha256) return path;
        File.Delete(path);
        throw new InvalidOperationException($"{image.FileName} doesn't match its published checksum, so it was deleted. Try again.");
    }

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
        await File.WriteAllTextAsync(Path.Combine(folder, SizeNote),
            LinuxAutoinstall.ExpectedDiskBytes(info.Installer, account.Desktop).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
    }

    /// <summary>About how much the install writes to its disk; the progress estimate.</summary>
    public ulong ExpectedDiskBytes(string folder) =>
        File.Exists(Path.Combine(folder, SizeNote)) && ulong.TryParse(File.ReadAllText(Path.Combine(folder, SizeNote)), CultureInfo.InvariantCulture, out var v)
            ? v
            : 8UL << 30;

    public Task<InstallStatusDto> StatusAsync(Guid vmId, CancellationToken ct) =>
        runner.RunAsync<InstallStatusDto>(ScriptNames.SetVmInstallMedia, new { action = "status", vmId = vmId.ToString() }, ScriptAccess.Read, ct: ct);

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

    private static string PipeName(Guid vmId) => $"GpuPvmInstall-{vmId:N}";

    /// <summary>
    /// Follows the installer's steps over the VM's COM1 pipe until cancelled. The pipe only exists while the VM runs,
    /// and installers that don't report simply never send anything, so this retries and never fails the install.
    /// </summary>
    public async Task WatchInstallerAsync(Guid vmId, Action<InstallerStep> report, CancellationToken ct)
    {
        var floor = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", PipeName(vmId), PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (InstallerLog.Parse(line, floor) is not { } step) continue;
                    floor = step.Percent;
                    report(step);
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                log.LogDebug(ex, "Installer pipe isn't readable yet");
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Waits for a guest to report its address over COM1; null if it hasn't by the time it's given.</summary>
    public async Task<string?> WaitForAddressAsync(Guid vmId, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                try
                {
                    await using var pipe = new NamedPipeClientStream(".", PipeName(vmId), PipeDirection.In, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync(5000, limit.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(pipe);
                    while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { } line)
                        if (InstallerLog.ParseAddress(line) is { } address) return address;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), limit.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public Task ClearSerialAsync(Guid vmId, CancellationToken ct) =>
        runner.RunRawAsync(ScriptNames.SetVmInstallMedia, new { action = "clearSerial", vmId = vmId.ToString() }, ScriptAccess.Write, ct: ct);

    public string InstallIso(string folder) => File.ReadAllText(Path.Combine(folder, UsedIsoNote)).Trim();

    public Task AttachSeedAsync(Guid vmId, string folder, CancellationToken ct) =>
        runner.RunRawAsync(ScriptNames.SetVmInstallMedia, new
        {
            action = "attachSeed",
            vmId = vmId.ToString(),
            seedPath = Path.Combine(folder, SeedFile),
            pipe = $@"\\.\pipe\{PipeName(vmId)}",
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
