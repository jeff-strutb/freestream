using System.Text;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace GpuPvmManager.Host.Services;

public sealed record LinuxGpuStatus(bool Working, string Message, string Detail, bool VulkanReady = false, bool DesktopReady = false);

/// <summary>
/// Linux guests over SSH (password from the native credential prompt; sudo uses the same password). Partitioned
/// GPUs: dxgkrnl as a DKMS module from Microsoft's kernel tree, the WSL D3D12/DXCore libraries in /usr/lib/wsl/lib
/// and the host driver store in /usr/lib/wsl/drivers. Dedicated GPUs: the distro's driver stack, or NVIDIA's .run.
/// SSH is guest work, not Hyper-V work, so it doesn't go through PowerShellRunner (spec-changes: Linux guests).
/// </summary>
public sealed class LinuxGuestService(
    PowerShellRunner runner,
    OperationJournal journal,
    DownloadService downloads,
    VendorDriverService vendors,
    ManifestStore manifests,
    GuestProfileStore profiles,
    DriverSyncService drivers,
    AppPaths paths,
    ILogger<LinuxGuestService> log)
{
    // On disk: /tmp can be held in memory, and the driver store is gigabytes.
    private const string Staging = "/var/tmp/gpupvm";

    private sealed class Session(SshClient ssh, SftpClient sftp, string password) : IDisposable
    {
        public SshClient Ssh { get; } = ssh;
        public SftpClient Sftp { get; } = sftp;
        public string Password { get; } = password;
        public HashSet<string> KnownDirs { get; } = [];

        public void Dispose()
        {
            Sftp.Dispose();
            Ssh.Dispose();
        }
    }

    private static async Task<Session> ConnectAsync(string address, int port, GuestCredential credential, CancellationToken ct)
    {
        var info = new ConnectionInfo(address, port, credential.UserName, new PasswordAuthenticationMethod(credential.UserName, credential.Password))
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        var ssh = new SshClient(info);
        var sftp = new SftpClient(info);
        await ssh.ConnectAsync(ct).ConfigureAwait(false);
        await sftp.ConnectAsync(ct).ConfigureAwait(false);
        return new Session(ssh, sftp, credential.Password);
    }

    /// <summary>Runs a command as the user; throws with its stderr on a non-zero exit.</summary>
    private static async Task<string> RunAsync(Session s, string command, CancellationToken ct)
    {
        using var cmd = s.Ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromMinutes(30);
        await cmd.ExecuteAsync(ct).ConfigureAwait(false);
        if (cmd.ExitStatus is not 0)
            throw new InvalidOperationException($"`{Shorten(command)}` failed ({cmd.ExitStatus}): {Last(cmd.Error)}");
        return cmd.Result;
    }

    /// <summary>Runs a command as root through sudo -S, passing the password on stdin (never on a command line).</summary>
    private static async Task<string> SudoAsync(Session s, string command, CancellationToken ct, Action<string>? onLine = null)
    {
        var quoted = "'" + command.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        using var cmd = s.Ssh.CreateCommand($"sudo -S -p '' bash -c {quoted}");
        cmd.CommandTimeout = TimeSpan.FromMinutes(60);
        var run = cmd.ExecuteAsync(ct);
        await using (var stdin = cmd.CreateInputStream())
        {
            var pw = Encoding.UTF8.GetBytes(s.Password + "\n");
            await stdin.WriteAsync(pw, ct).ConfigureAwait(false);
            Array.Clear(pw);
        }
        if (onLine is null) await run.ConfigureAwait(false);
        else await FollowAsync(cmd.OutputStream, run, onLine, ct).ConfigureAwait(false);
        if (cmd.ExitStatus is not 0)
            throw new InvalidOperationException($"`sudo {Shorten(command)}` failed ({cmd.ExitStatus}): {Last(cmd.Error)}");
        return cmd.Result;
    }

    /// <summary>Passes each line of a running command's output along, until the command ends.</summary>
    private static async Task FollowAsync(Stream output, Task run, Action<string> onLine, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = new StreamReader(output);
        var follow = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync(stop.Token).ConfigureAwait(false) is { } line)
                if (line.Trim().Length > 0) onLine(line.Trim());
        }, stop.Token);
        try
        {
            await run.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await follow.ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static string Shorten(string c) => c.Length <= 80 ? c : c[..77] + "...";
    private static string Last(string s) => string.Join(" ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3)).Trim();

    private static void Upload(Session s, string remotePath, byte[] content)
    {
        EnsureRemoteDir(s, remotePath[..remotePath.LastIndexOf('/')]);
        using var ms = new MemoryStream(content);
        s.Sftp.UploadFile(ms, remotePath, canOverride: true);
    }

    private static void UploadFile(Session s, string localPath, string remotePath)
    {
        EnsureRemoteDir(s, remotePath[..remotePath.LastIndexOf('/')]);
        using var fs = File.OpenRead(localPath);
        s.Sftp.UploadFile(fs, remotePath, canOverride: true);
    }

    private static void EnsureRemoteDir(Session s, string dir)
    {
        if (s.KnownDirs.Contains(dir)) return;
        var path = "";
        foreach (var part in dir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + part;
            if (s.KnownDirs.Add(path) && !s.Sftp.Exists(path)) s.Sftp.CreateDirectory(path);
        }
    }

    public async Task<LinuxGuestInfo> DetectAsync(string address, int port, GuestCredential credential, CancellationToken ct = default)
    {
        using var s = await ConnectAsync(address, port, credential, ct).ConfigureAwait(false);
        return await DetectAsync(s, ct).ConfigureAwait(false);
    }

    private static async Task<LinuxGuestInfo> DetectAsync(Session s, CancellationToken ct)
    {
        var osRelease = await RunAsync(s, "cat /etc/os-release", ct).ConfigureAwait(false);
        var uname = await RunAsync(s, "uname -r", ct).ConfigureAwait(false);
        return LinuxGuestInfo.Parse(osRelease, uname);
    }

    /// <summary>
    /// Full GPU-P setup in a running Linux guest: packages, dxgkrnl (DKMS), the WSL libraries and the host driver store.
    /// </summary>
    public async Task<LinuxGpuStatus> SetupPartitionedAsync(VmInfo vm, PartitionableGpu gpu, string address, int port, GuestCredential credential,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.GuestDriver, $"Set up {gpu.FriendlyName} in {vm.Name} (Linux)", vm.Id, vm.Name,
            [("connect", "Connect over SSH"), ("packages", "Install build tools and Mesa"), ("dxgkrnl", "Build and load dxgkrnl"),
             ("libraries", "Install the D3D12 libraries"), ("drivers", "Copy the host driver"), ("vulkan", "Build the Vulkan driver"), ("desktop", "Build the desktop's GPU driver"), ("verify", "Check the GPU")]);
        void Report(string step, int pct, string text) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(x => x.Name == step) + 1, op.Steps.Count, pct, text));
        try
        {
            using var s = await journal.RunStepAsync(op, "connect", () => ConnectAsync(address, port, credential, ct)).ConfigureAwait(false);
            var guest = await DetectAsync(s, ct).ConfigureAwait(false);
            if (guest.Family == LinuxFamily.Unknown)
                throw new InvalidOperationException($"{guest.PrettyName} isn't a distribution the app can build the GPU drivers on (Ubuntu and Debian).");
            if (guest.KernelVersion is not { } kernel)
                throw new InvalidOperationException($"Can't read the kernel version from \"{guest.KernelRelease}\".");

            await journal.RunStepAsync(op, "packages", async () =>
            {
                Report("packages", 10, $"Installing packages on {guest.PrettyName}");
                await SudoAsync(s, LinuxGuestPlan.InstallBuildAndMesa(guest.Family), ct, line => Report("packages", 50, Shorten(line))).ConfigureAwait(false);
            }).ConfigureAwait(false);

            var branch = await journal.RunStepAsync(op, "dxgkrnl", async () =>
            {
                var branches = LinuxGuestPlan.ParseBranchNames(await downloads.GetStringAsync(LinuxGuestPlan.BranchesUrl, ct: ct).ConfigureAwait(false));
                var b = LinuxGuestPlan.DxgkrnlBranch(branches, kernel)
                        ?? throw new InvalidOperationException($"No dxgkrnl source matches kernel {guest.KernelRelease}.");
                var version = b.Replace("linux-msft-wsl-", "", StringComparison.Ordinal).Replace(".y", "", StringComparison.Ordinal);
                var src = $"{Staging}/dxgkrnl-{version}";
                await RunAsync(s, $"rm -rf {src}", ct).ConfigureAwait(false);
                var n = 0;
                foreach (var file in LinuxGuestPlan.DxgkrnlSourceFiles)
                {
                    n++;
                    Report("dxgkrnl", 5 + 40 * n / LinuxGuestPlan.DxgkrnlSourceFiles.Length, $"Fetching {Path.GetFileName(file)} from {b}");
                    var text = await downloads.GetStringAsync(LinuxGuestPlan.RawSourceUrl(b, file), ct: ct).ConfigureAwait(false);
                    var target = file.StartsWith("include/", StringComparison.Ordinal) ? $"{src}/{file}" : $"{src}/{Path.GetFileName(file)}";
                    Upload(s, target, Encoding.UTF8.GetBytes(LinuxGuestPlan.PrepareSource(file, text)));
                }
                Upload(s, $"{src}/dkms.conf", Encoding.UTF8.GetBytes(LinuxGuestPlan.DkmsConf(version)));
                Report("dxgkrnl", 60, "Building dxgkrnl (DKMS)");
                var name = LinuxGuestPlan.DkmsName;
                try
                {
                    await SudoAsync(s,
                        $"set -e; dkms remove {name}/{version} --all >/dev/null 2>&1 || true; rm -rf /usr/src/{name}-{version}; " +
                        $"cp -r {src} /usr/src/{name}-{version}; dkms add {name}/{version}; dkms build {name}/{version}; dkms install --force {name}/{version}; " +
                        $"echo {name} > /etc/modules-load.d/{name}.conf; modprobe {name}", ct, line => Report("dxgkrnl", 70, Shorten(line))).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    // The compiler's own errors, which is what explains a failed build.
                    var errors = await SudoAsync(s, $"grep -E 'error:|Error [0-9]' /var/lib/dkms/{name}/{version}/build/make.log | head -20", ct).ConfigureAwait(false);
                    log.LogError("dxgkrnl {Version} didn't build on {Kernel}: {Errors}", version, guest.KernelRelease, errors);
                    throw new InvalidOperationException($"dxgkrnl {version} doesn't compile on kernel {guest.KernelRelease}.\n{errors}", ex);
                }
                return b;
            }).ConfigureAwait(false);

            var wslVersion = await journal.RunStepAsync(op, "libraries", async () =>
            {
                var release = LinuxGuestPlan.WslMsi(await downloads.GetStringAsync(LinuxGuestPlan.WslLatestReleaseUrl, ct: ct).ConfigureAwait(false))
                              ?? throw new InvalidOperationException("The latest WSL release has no x64 MSI.");
                var msi = await downloads.DownloadAsync(release.Url, $"wsl-{release.Version}-x64.msi", null,
                    new SyncProgress<DownloadProgress>(p => Report("libraries", p.Percent / 2, $"Downloading WSL {release.Version}: {p.Received / 1048576} MB")), ct).ConfigureAwait(false);
                var libs = await runner.RunAsync<WslLibrariesDto>(ScriptNames.GetWslLibraries, new
                {
                    msiPath = msi,
                    destination = Path.Combine(Path.GetDirectoryName(msi)!, $"wsl-{release.Version}"),
                }, ScriptAccess.Write, ct: ct).ConfigureAwait(false);
                foreach (var (fileName, local) in libs.Libraries)
                {
                    Report("libraries", 60, $"Copying {fileName}");
                    UploadFile(s, local, $"{Staging}/lib/{fileName}");
                }
                await SudoAsync(s,
                    $"set -e; mkdir -p {LinuxGuestPlan.WslLibDir}; cp {Staging}/lib/*.so {LinuxGuestPlan.WslLibDir}/; chmod 755 {LinuxGuestPlan.WslLibDir}/*.so; " +
                    $"echo {LinuxGuestPlan.WslLibDir} > /etc/ld.so.conf.d/ld.wsl.conf; ldconfig", ct).ConfigureAwait(false);
                return release.Version;
            }).ConfigureAwait(false);

            await journal.RunStepAsync(op, "drivers", () => SyncDriverStoreAsync(s, vm, gpu,
                new SyncProgress<ScriptProgress>(p => Report("drivers", p.Percent, p.Text)), ct)).ConfigureAwait(false);

            // OpenGL works without this, so a failed build is reported in the result rather than undoing the GPU.
            var vulkanProblem = await journal.RunStepAsync(op, "vulkan", () =>
                BuildVulkanAsync(s, guest, (pct, text) => Report("vulkan", pct, text), ct)).ConfigureAwait(false);

            // The same: without this, programs still have OpenGL through gpu-run and the desktop stays on the CPU.
            var desktopProblem = await journal.RunStepAsync(op, "desktop", () =>
                BuildDesktopAsync(s, guest, (pct, text) => Report("desktop", pct, text), ct)).ConfigureAwait(false);

            var status = await journal.RunStepAsync(op, "verify", async () =>
            {
                Report("verify", 10, "Making the GPU the default for programs");
                await SudoAsync(s, LinuxGuestPlan.EnableD3d12, ct).ConfigureAwait(false);
                Report("verify", 50, "Checking what Linux renders with");
                return await VerifyPartitionedAsync(s, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (vulkanProblem is not null)
                status = status with { Message = $"{status.Message} {vulkanProblem.Reason}", Detail = $"{status.Detail}\n{vulkanProblem.Detail}".Trim() };
            if (desktopProblem is not null)
                status = status with { Message = $"{status.Message} {desktopProblem.Reason}", Detail = $"{status.Detail}\n{desktopProblem.Detail}".Trim() };
            profiles.Update(vm.Id, p => p with { DxgkrnlBranch = branch, WslVersion = wslVersion });
            await SudoAsync(s, LinuxAutoinstall.RemoveAddressReport, ct).ConfigureAwait(false);
            if (!status.Working || !status.VulkanReady || !status.DesktopReady) await TryGatherDiagnosticsAsync(vm, address, port, credential, ct).ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
            return status;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Linux GPU setup failed for {Vm}", vm.Name);
            if (ex is not OperationCanceledException) await TryGatherDiagnosticsAsync(vm, address, port, credential, CancellationToken.None).ConfigureAwait(false);
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Reads what explains a GPU problem from the guest into the app's log folder, which Export Diagnostics includes.
    /// Returns the file it wrote.
    /// </summary>
    public async Task<string> GatherDiagnosticsAsync(VmInfo vm, string address, int port, GuestCredential credential, CancellationToken ct = default)
    {
        using var s = await ConnectAsync(address, port, credential, ct).ConfigureAwait(false);
        var text = await SudoAsync(s, LinuxGuestPlan.GuestDiagnostics, ct).ConfigureAwait(false);
        var safeName = string.Concat(vm.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        Directory.CreateDirectory(paths.Logs);
        var path = Path.Combine(paths.Logs, $"guest-{safeName}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        await File.WriteAllTextAsync(path, text, ct).ConfigureAwait(false);
        return path;
    }

    /// <summary>After a setup problem. Gathering is extra, so its own failure never replaces the problem it's explaining.</summary>
    private async Task TryGatherDiagnosticsAsync(VmInfo vm, string address, int port, GuestCredential credential, CancellationToken ct)
    {
        try
        {
            log.LogInformation("Guest diagnostics for {Vm}: {Path}", vm.Name, await GatherDiagnosticsAsync(vm, address, port, credential, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Couldn't gather guest diagnostics from {Vm}", vm.Name);
        }
    }

    private sealed record BuildProblem(string Reason, string Detail);

    /// <summary>Builds the Vulkan driver in the guest. Null when it's there; otherwise why it isn't.</summary>
    private async Task<BuildProblem?> BuildVulkanAsync(Session s, LinuxGuestInfo guest, Action<int, string> report, CancellationToken ct)
    {
        if (LinuxGuestPlan.BuildVulkan(guest.Family) is not { } script)
            return new BuildProblem($"The app can't build the Vulkan driver on {guest.PrettyName} yet, only on Ubuntu and Debian.", "");

        Upload(s, $"{Staging}/build-dzn.sh", Encoding.UTF8.GetBytes(script));
        var percent = 0;
        try
        {
            await SudoAsync(s, $"bash {Staging}/build-dzn.sh", ct, line =>
            {
                var step = LinuxGuestPlan.DznBuildStep(line);
                if (step is not null) percent = step.Value.Percent;
                report(percent, step?.Text ?? Shorten(line));
            }).ConfigureAwait(false);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            var tail = await SudoAsync(s, $"tail -15 {LinuxGuestPlan.DznBuildLog}", ct).ConfigureAwait(false);
            log.LogError(ex, "The Vulkan driver didn't build on {Guest}: {Log}", guest.PrettyName, tail);
            return new BuildProblem($"The Vulkan driver didn't build. The log is {LinuxGuestPlan.DznBuildLog} in the guest.", tail.Trim());
        }
    }

    /// <summary>Builds and selects the Mesa that puts the desktop and login screen on the GPU. Null when it's there; otherwise why it isn't.</summary>
    private async Task<BuildProblem?> BuildDesktopAsync(Session s, LinuxGuestInfo guest, Action<int, string> report, CancellationToken ct)
    {
        if (LinuxGuestPlan.BuildDesktop(guest.Family) is not { } script)
            return new BuildProblem($"The app can't put the desktop on the GPU on {guest.PrettyName}.", "");

        foreach (var patch in LinuxGuestPlan.MesaDesktopPatches)
            Upload(s, $"{Staging}/{patch}", LinuxGuestPlan.MesaDesktopPatch(patch));
        Upload(s, $"{Staging}/build-desktop.sh", Encoding.UTF8.GetBytes(script));
        var percent = 0;
        try
        {
            await SudoAsync(s, $"bash {Staging}/build-desktop.sh", ct, line =>
            {
                var step = LinuxGuestPlan.DesktopBuildStep(line);
                if (step is not null) percent = step.Value.Percent;
                report(percent, step?.Text ?? Shorten(line));
            }).ConfigureAwait(false);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            var tail = await SudoAsync(s, $"tail -15 {LinuxGuestPlan.DesktopBuildLog}", ct).ConfigureAwait(false);
            log.LogError(ex, "The desktop's GPU driver didn't build on {Guest}: {Log}", guest.PrettyName, tail);
            return new BuildProblem($"The desktop stays on the CPU: its GPU driver didn't build. The log is {LinuxGuestPlan.DesktopBuildLog} in the guest.", tail.Trim());
        }
    }

    /// <summary>After a host driver update: copy the new driver store into the Linux guest.</summary>
    public async Task<DriverSyncResult> SyncDriversAsync(VmInfo vm, PartitionableGpu gpu, string address, int port, GuestCredential credential,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.DriverSync, $"Sync drivers to {vm.Name} (Linux)", vm.Id, vm.Name, [("copy", "Copy the host driver over SSH")]);
        try
        {
            using var s = await ConnectAsync(address, port, credential, ct).ConfigureAwait(false);
            var manifest = await journal.RunStepAsync(op, "copy", () => SyncDriverStoreAsync(s, vm, gpu,
                new SyncProgress<ScriptProgress>(p => progress?.Report(new OperationProgress(op, "copy", 1, 1, p.Percent, p.Text))), ct)).ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
            return new DriverSyncResult(manifest, RestartRequired: true, PendingRebootFiles: 0);
        }
        catch (Exception ex)
        {
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }

    private async Task<DriverManifest> SyncDriverStoreAsync(Session s, VmInfo vm, PartitionableGpu gpu, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        var files = await drivers.EnumerateAsync(gpu, new SyncProgress<ScriptProgress>(p => progress.Report(new ScriptProgress(2, p.Text))), ct).ConfigureAwait(false);
        var previous = manifests.ReadMirror(vm.Id);
        // Only the GPU's own packages: AMD's OpenGL/OpenCL/Vulkan component packages are Windows DLLs.
        var manifest = DriverSyncService.BuildManifest(gpu, files, "ssh") with
        {
            RepoFolders = files.RepoFolders.Select(r => r.Name).ToList(), LooseFiles = [], OpenGlFolders = [],
        };
        var n = 0;
        foreach (var repo in files.RepoFolders)
        {
            n++;
            var hostFiles = Directory.EnumerateFiles(repo.HostPath, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)).ToList();   // AMD keeps its logs open
            var i = 0;
            foreach (var f in hostFiles)
            {
                i++;
                if (i % 20 == 1) progress.Report(new ScriptProgress(5 + 80 * (n - 1) / files.RepoFolders.Length + 80 * i / hostFiles.Count / files.RepoFolders.Length, $"Copying {repo.Name}: {i} of {hostFiles.Count}"));
                var rel = Path.GetRelativePath(repo.HostPath, f).Replace('\\', '/');
                UploadFile(s, f, $"{Staging}/drivers/{repo.Name}/{rel}");
            }
        }
        var diff = ManifestDiff.Compute(previous, manifest.RepoFolders, []);
        var removals = string.Join(" ", diff.RemovedRepoFolders.Where(r => !r.Contains('/') && r != "." && r != "..")
            .Select(r => $"'{LinuxGuestPlan.WslDriversDir}/{r}'"));
        Upload(s, $"{Staging}/GpuPvmManager.json", Encoding.UTF8.GetBytes(manifest.ToJson()));
        Upload(s, $"{Staging}/{LinuxGuestPlan.AmdGuidShimSource}", LinuxGuestPlan.AmdGuidShim());
        progress.Report(new ScriptProgress(90, "Installing the driver files"));
        await SudoAsync(s,
            $"set -e; mkdir -p {LinuxGuestPlan.WslDriversDir}; " +
            (removals.Length > 0 ? $"rm -rf {removals}; " : "") +
            $"cp -r {Staging}/drivers/. {LinuxGuestPlan.WslDriversDir}/; cp {Staging}/GpuPvmManager.json {LinuxGuestPlan.WslDriversDir}/; " +
            $"rm -rf {Staging}/drivers; {LinuxGuestPlan.InstallAmdGuidShim(Staging)}; " +
            $"chmod -R a+rX {LinuxGuestPlan.WslDriversDir}", ct).ConfigureAwait(false);
        manifests.WriteMirror(vm.Id, manifest);
        return manifest;
    }

    private static async Task<LinuxGpuStatus> VerifyPartitionedAsync(Session s, CancellationToken ct)
    {
        var out1 = await RunAsync(s,
            "if [ -e /dev/dxg ]; then echo DXG=yes; else echo DXG=no; fi; lsmod | grep -c '^dxgkrnl' || true; ls /usr/lib/wsl/lib 2>/dev/null | tr '\\n' ' '",
            ct).ConfigureAwait(false);
        if (!out1.Contains("DXG=yes", StringComparison.Ordinal))
            return new LinuxGpuStatus(false, "/dev/dxg isn't present. Restart the virtual machine; if it's still missing, dxgkrnl didn't load.", out1.Trim());

        // The device existing doesn't mean anything renders on it.
        var renderer = (await RunAsync(s, LinuxGuestPlan.RendererProbe, ct).ConfigureAwait(false)).Trim();
        var vulkanProbe = (await RunAsync(s, LinuxGuestPlan.VulkanProbe, ct).ConfigureAwait(false)).Trim();
        var vulkan = LinuxGuestPlan.VulkanOnGpu(vulkanProbe);
        var desktop = (await RunAsync(s, LinuxGuestPlan.DesktopProbe, ct).ConfigureAwait(false)).Trim();
        var desktopReady = desktop.Contains("D3D12", StringComparison.Ordinal);
        var desktopText = desktopReady ? " The login screen and desktop use the GPU once the virtual machine has restarted." : "";
        return LinuxGuestPlan.RendersOnGpu(renderer) switch
        {
            true when vulkan is not null => new LinuxGpuStatus(true,
                $"The GPU is rendering in Linux with OpenGL and {vulkan}. Vulkan uses Mesa's experimental Dozen driver, which has no tessellation.{desktopText}",
                $"{renderer}\n{vulkanProbe}\n{desktop}".Trim(), VulkanReady: true, DesktopReady: desktopReady),
            true => new LinuxGpuStatus(true, $"The GPU is rendering in Linux with OpenGL. Vulkan isn't working.{desktopText}", $"{renderer}\n{desktop}".Trim(), DesktopReady: desktopReady),
            false => new LinuxGpuStatus(false, "The GPU device is there, but Linux is still rendering on the CPU.", renderer),
            _ => new LinuxGpuStatus(false, "The GPU device is there, but the app couldn't confirm that anything renders on it.", out1.Trim()),
        };
    }

    /// <summary>Checks a Linux guest's GPU over SSH: dxgkrnl for a partitioned GPU, the kernel driver for a dedicated one.</summary>
    public async Task<LinuxGpuStatus> VerifyAsync(VmInfo vm, string address, int port, GuestCredential credential, CancellationToken ct = default)
    {
        using var s = await ConnectAsync(address, port, credential, ct).ConfigureAwait(false);
        if (vm.Gpu is not null) return await VerifyPartitionedAsync(s, ct).ConfigureAwait(false);
        var out1 = await RunAsync(s, "lspci -k 2>/dev/null | grep -A3 -Ei 'vga|3d|display' || true", ct).ConfigureAwait(false);
        var driver = out1.Split('\n').FirstOrDefault(l => l.Contains("Kernel driver in use", StringComparison.Ordinal))?.Split(':').Last().Trim();
        return driver is { Length: > 0 }
            ? new LinuxGpuStatus(true, $"GPU working: kernel driver {driver}.", out1.Trim())
            : new LinuxGpuStatus(false, "No kernel driver is bound to the GPU.", out1.Trim());
    }

    /// <summary>
    /// Dedicated GPU in a Linux guest: AMD and Intel use the in-kernel driver with the distro's firmware and Mesa;
    /// NVIDIA's latest Linux driver (.run) is downloaded and installed with DKMS.
    /// </summary>
    public async Task<LinuxGpuStatus> SetupDedicatedAsync(VmInfo vm, DisplayAdapter adapter, string address, int port, GuestCredential credential,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.GuestDriver, $"Install the {adapter.FriendlyName} driver in {vm.Name} (Linux)", vm.Id, vm.Name,
            [("connect", "Connect over SSH"), ("install", "Install the driver"), ("verify", "Check the GPU")]);
        void Report(string step, int pct, string text) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(x => x.Name == step) + 1, op.Steps.Count, pct, text));
        try
        {
            using var s = await journal.RunStepAsync(op, "connect", () => ConnectAsync(address, port, credential, ct)).ConfigureAwait(false);
            var guest = await DetectAsync(s, ct).ConfigureAwait(false);
            await journal.RunStepAsync(op, "install", async () =>
            {
                if (adapter.Vendor == GpuVendor.Nvidia)
                {
                    var release = await vendors.NvidiaLinuxAsync(adapter, ct).ConfigureAwait(false)
                                  ?? throw new InvalidOperationException($"NVIDIA lists no Linux driver for {adapter.FriendlyName}.");
                    var run = await downloads.DownloadAsync(release.DownloadUrl, release.FileName, null,
                        new SyncProgress<DownloadProgress>(p => Report("install", p.Percent / 2, $"Downloading NVIDIA {release.Version}")), ct).ConfigureAwait(false);
                    await SudoAsync(s, LinuxGuestPlan.InstallBuildAndMesa(guest.Family), ct).ConfigureAwait(false);
                    Report("install", 60, $"Uploading NVIDIA {release.Version}");
                    UploadFile(s, run, $"{Staging}/{release.FileName}");
                    Report("install", 70, $"Installing NVIDIA {release.Version}");
                    await SudoAsync(s, $"sh {Staging}/{release.FileName} --silent --dkms --disable-nouveau", ct).ConfigureAwait(false);
                    profiles.Update(vm.Id, p => p with { GuestVendorDriver = release.Version });
                }
                else
                {
                    Report("install", 20, $"Installing firmware and Mesa on {guest.PrettyName}");
                    await SudoAsync(s, LinuxGuestPlan.InstallDedicatedMesa(guest.Family), ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            var status = await journal.RunStepAsync(op, "verify", () => VerifyAsync(vm with { Gpu = null }, address, port, credential, ct)).ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
            return status;
        }
        catch (Exception ex)
        {
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }
}
