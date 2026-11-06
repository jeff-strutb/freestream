using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Events;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Core.Validation;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>Everything the Create flow collects. AdminPassword is never journaled.</summary>
public sealed record CreateVmRequest
{
    public required string Name { get; init; }
    public required string Folder { get; init; }
    public required int ProcessorCount { get; init; }
    public required ulong StartupMemoryBytes { get; init; }
    public required bool NewDisk { get; init; }
    public required string VhdxPath { get; init; }
    public ulong VhdxSizeBytes { get; init; }
    public string? SwitchName { get; init; }
    public string? IsoPath { get; init; }
    public bool AutoDeploy { get; init; }
    public int ImageIndex { get; init; }
    public string UiLanguage { get; init; } = "en-US";
    public string Locale { get; init; } = "en-US";
    public string? AdminName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? AdminPassword { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? ProductKey { get; init; }
    public string? GpuInstancePath { get; init; }
    public int GpuPercent { get; init; } = 100;
    public GuestOs GuestOs { get; init; } = GuestOs.Windows;
    public string? LinuxAddress { get; init; }

    /// <summary>Install Linux with no prompts. AdminName and AdminPassword are its account.</summary>
    public bool LinuxSilent { get; init; }
    /// <summary>Download this instead of using IsoPath.</summary>
    public DistroImage? LinuxImage { get; init; }
    public bool LinuxDesktop { get; init; } = true;
    public string TimeZone { get; init; } = "Etc/UTC";
    /// <summary>Keep a downloaded ISO for next time, rather than deleting it after the install.</summary>
    public bool KeepIso { get; init; } = true;
    /// <summary>Secure Boot is the user's choice in New VM, and off by default there.</summary>
    public bool SecureBootOff { get; init; }
    /// <summary>Set by the automatic install; null is DHCP.</summary>
    public StaticIp? StaticIp { get; init; }
}

public enum GpuChangeKind { None, SetAllocation, SwitchGpu, Add, Remove }

/// <summary>Changes applied to an Off VM in one journaled operation.</summary>
public sealed record VmChangeRequest
{
    public int? ProcessorCount { get; init; }
    public ulong? StartupMemoryBytes { get; init; }
    public GpuChangeKind GpuChange { get; init; }
    public string? GpuInstancePath { get; init; }
    public int GpuPercent { get; init; } = 100;
    public bool RemoveDriverFilesWithGpu { get; init; }
    public bool FixSettings { get; init; }
}

/// <summary>A failed operation, with the translated root cause.</summary>
public sealed class OperationFailedException(OperationRecord op, Translation translation, Exception inner)
    : Exception(translation.Cause, inner)
{
    public OperationRecord Operation { get; } = op;
    public Translation Translation { get; } = translation;
}

/// <summary>
/// Journaled multi-step operations: Create virtual machine, apply changes to an existing VM, driver sync,
/// and recovery of operations interrupted by a crash.
/// </summary>
public sealed class VmOperations(
    OperationJournal journal,
    VmService vms,
    GpuPartitionService gpus,
    PolicyService policy,
    DriverSyncService drivers,
    ImageDeployService images,
    DiagnosticsService diagnostics,
    ManifestStore manifests,
    SettingsStore settings,
    GuestProfileStore profiles,
    LinuxDeployService linux,
    OsLibraryService library,
    LinuxGuestService linuxGuests,
    ILogger<VmOperations> log)
{
    private static readonly JsonSerializerOptions RequestJson = new(ScriptProtocol.JsonOptions);

    public static class CreateSteps
    {
        public const string Preflight = "preflight";
        public const string Media = "media";
        public const string Disk = "disk";
        public const string Vm = "vm";
        public const string Firmware = "firmware";
        public const string GpuSettings = "gpuSettings";
        public const string Integration = "integration";
        public const string Graphics = "graphics";
        public const string Drivers = "drivers";
        public const string Install = "install";
        public const string GpuSetup = "gpuSetup";
        public const string Finish = "finish";
    }

    private static readonly (string, string)[] CreateStepList =
    [
        (CreateSteps.Preflight, "Preflight"),
        (CreateSteps.Media, "Installer"),
        (CreateSteps.Disk, "Disk"),
        (CreateSteps.Vm, "Virtual machine"),
        (CreateSteps.Firmware, "Firmware and security"),
        (CreateSteps.GpuSettings, "GPU-P settings"),
        (CreateSteps.Integration, "Integration services"),
        (CreateSteps.Graphics, "Graphics"),
        (CreateSteps.Drivers, "Drivers"),
        (CreateSteps.Install, "Install the operating system"),
        (CreateSteps.GpuSetup, "Set up the GPU"),
        (CreateSteps.Finish, "Finish"),
    ];

    // ------------------------------------------------------------------ Create

    /// <param name="confirmPolicyFix">Asks the user to apply R1 (restarts vmms). Return false to stop.</param>
    public async Task<Guid> CreateAsync(CreateVmRequest request, InventorySnapshot snapshot,
        Func<Task<bool>> confirmPolicyFix, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.CreateVm, $"Create {request.Name}", null, request.Name, CreateStepList,
            JsonSerializer.SerializeToNode(request, RequestJson) as JsonObject);
        return await RunCreateAsync(op, request, snapshot, confirmPolicyFix, progress, ct).ConfigureAwait(false);
    }

    /// <summary>An interrupted Create can resume unless it would have to re-run the automatic deploy, which needs the password again.</summary>
    public static bool CanResume(OperationRecord op)
    {
        if (op.Kind != OperationKinds.CreateVm) return op.Kind is OperationKinds.DriverSync or OperationKinds.ModifyVm;
        var disk = op.Steps.FirstOrDefault(s => s.Name == CreateSteps.Disk);
        var media = op.Steps.FirstOrDefault(s => s.Name == CreateSteps.Media);
        var auto = op.Request?["autoDeploy"]?.GetValue<bool>() ?? false;
        var linux = op.Request?["linuxSilent"]?.GetValue<bool>() ?? false;
        return (!auto || disk?.State is StepState.Done or StepState.Skipped)
               && (!linux || media?.State is StepState.Done or StepState.Skipped);
    }

    public async Task<Guid> ResumeCreateAsync(OperationRecord op, InventorySnapshot snapshot,
        Func<Task<bool>> confirmPolicyFix, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (!CanResume(op)) throw new InvalidOperationException("This operation can't be resumed; roll it back instead.");
        var request = op.Request!.Deserialize<CreateVmRequest>(RequestJson)!;
        journal.PrepareResume(op);
        return await RunCreateAsync(op, request, snapshot, confirmPolicyFix, progress, ct).ConfigureAwait(false);
    }

    private async Task<Guid> RunCreateAsync(OperationRecord op, CreateVmRequest r, InventorySnapshot snapshot,
        Func<Task<bool>> confirmPolicyFix, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var gpu = r.GpuInstancePath is null ? null : snapshot.Host.FindGpu(r.GpuInstancePath);
        var vmId = op.Created.VmId ?? Guid.Empty;
        var report = Reporter(op, progress);

        bool Pending(string step) => op.Steps.Any(s => s.Name == step && s.State is not (StepState.Done or StepState.Skipped));

        try
        {
            if (r.GpuInstancePath is not null && gpu is null)
                throw new InvalidOperationException("The selected GPU is no longer partitionable on this host.");

            if (Pending(CreateSteps.Preflight))
                await journal.RunStepAsync(op, CreateSteps.Preflight, async () =>
                {
                    report(CreateSteps.Preflight, new ScriptProgress(0, "Checking the host"));
                    var free = DriveFreeBytes(r.VhdxPath);
                    var messages = ResourceValidator.Validate(new ResourceRequest(
                            r.ProcessorCount, r.StartupMemoryBytes, r.NewDisk ? r.VhdxSizeBytes : null, r.GpuInstancePath, r.GpuPercent),
                        new HostSnapshot(snapshot.Host, snapshot.Vms, settings.Current.HostMemoryReserveBytes, free));
                    var hard = messages.FirstOrDefault(m => m.Severity == Severity.Hard);
                    if (hard is not null) throw new InvalidOperationException(hard.Message);
                    if (r.NewDisk && free is { } f && f < ProvenRules.MinVhdxBytes)
                        throw new InvalidOperationException($"The target volume has {Format.Bytes(f)} free; at least {Format.Bytes(ProvenRules.MinVhdxBytes)} is needed.");

                    if (gpu is not null && snapshot.Host.IsServerSku && !snapshot.Host.PolicyCompliant)
                    {
                        if (!await confirmPolicyFix().ConfigureAwait(false))
                            throw new InvalidOperationException("Windows Server blocks GPU partitioning until the device-assignment policy is fixed.");
                        await policy.ApplyAsync(Sub(report, CreateSteps.Preflight), ct).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            var mediaFolder = linux.WorkFolder(op.Id);
            if (Pending(CreateSteps.Media))
            {
                if (!r.LinuxSilent && r.LinuxImage is null) journal.SkipStep(op, CreateSteps.Media, "Not needed");
                else
                {
                    journal.RecordCreated(op, c =>
                    {
                        if (!c.Folders.Contains(mediaFolder, StringComparer.OrdinalIgnoreCase)) c.Folders.Add(mediaFolder);
                    });
                    await journal.RunStepAsync(op, CreateSteps.Media, async () =>
                    {
                        var sub = Sub(report, CreateSteps.Media);
                        var iso = r.LinuxImage is { } image ? (await library.EnsureAsync(image, sub, ct).ConfigureAwait(false)).Path : r.IsoPath!;
                        if (!r.LinuxSilent)
                        {
                            linux.RecordIso(mediaFolder, iso);
                            return;
                        }
                        var account = new LinuxAccount(r.Name, r.AdminName!,
                            Sha512Crypt.Hash(r.AdminPassword ?? throw new InvalidOperationException("The password is required.")),
                            r.TimeZone, LinuxAutoinstall.LocaleFor(r.Locale), r.LinuxDesktop, r.StaticIp);
                        await linux.PrepareAsync(mediaFolder, iso, account, r.SwitchName is not null, sub, ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Disk))
            {
                if (!r.NewDisk)
                    journal.SkipStep(op, CreateSteps.Disk, "Existing virtual hard disk");
                else
                {
                    var vhdxDir = Path.GetDirectoryName(r.VhdxPath)!;
                    var dirExisted = Directory.Exists(vhdxDir);
                    // Record before running: a crash mid-step still lets Roll back delete it.
                    journal.RecordCreated(op, c =>
                    {
                        if (!c.VhdxPaths.Contains(r.VhdxPath, StringComparer.OrdinalIgnoreCase)) c.VhdxPaths.Add(r.VhdxPath);
                        if (!dirExisted && !c.Folders.Contains(vhdxDir, StringComparer.OrdinalIgnoreCase)) c.Folders.Add(vhdxDir);
                    });
                    string[] mounts = r.AutoDeploy ? [r.VhdxPath, r.IsoPath!] : [];
                    await journal.RunStepAsync(op, CreateSteps.Disk, async () =>
                    {
                        if (r.AutoDeploy)
                            await images.DeployAsync(r.VhdxPath, r.VhdxSizeBytes, r.IsoPath!, r.ImageIndex,
                                new UnattendOptions(r.AdminName!, r.AdminPassword ?? throw new InvalidOperationException("The administrator password is required."),
                                    r.Name, r.UiLanguage, r.Locale, r.ProductKey),
                                r.StaticIp, Sub(report, CreateSteps.Disk), ct).ConfigureAwait(false);
                        else
                            await images.CreateEmptyDiskAsync(r.VhdxPath, r.VhdxSizeBytes, ct).ConfigureAwait(false);
                    }, mounts).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Vm))
            {
                var vmFolder = Path.Combine(r.Folder, r.Name);
                var folderExisted = Directory.Exists(vmFolder);
                vmId = await journal.RunStepAsync(op, CreateSteps.Vm, async () =>
                {
                    report(CreateSteps.Vm, new ScriptProgress(0, "Creating the virtual machine"));
                    var created = await vms.CreateAsync(r.Name, r.Folder, r.VhdxPath, r.StartupMemoryBytes, r.ProcessorCount, r.SwitchName, ct)
                        .ConfigureAwait(false);
                    journal.RecordCreated(op, c =>
                    {
                        c.VmId = created;
                        if (!folderExisted) c.Folders.Add(vmFolder);
                    });
                    journal.SetVm(op, created);
                    profiles.Update(created, p => p with { GuestOs = r.GuestOs, LinuxAddress = r.LinuxAddress ?? r.StaticIp?.Address ?? p.LinuxAddress });
                    return created;
                }).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Firmware))
                await journal.RunStepAsync(op, CreateSteps.Firmware, async () =>
                {
                    var downloaded = r.LinuxSilent || r.LinuxImage is not null;
                    var iso = downloaded ? linux.InstallIso(mediaFolder) : r.AutoDeploy ? null : r.IsoPath;
                    await vms.ConfigureFirmwareAsync(vmId, iso, r.GuestOs, !r.SecureBootOff, ct).ConfigureAwait(false);
                    if (r.LinuxSilent) await linux.AttachSeedAsync(vmId, mediaFolder, ct).ConfigureAwait(false);
                    else if (downloaded) Directory.Delete(mediaFolder, recursive: true);
                }).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.GpuSettings))
            {
                if (gpu is null) journal.SkipStep(op, CreateSteps.GpuSettings, "No GPU");
                else await journal.RunStepAsync(op, CreateSteps.GpuSettings, () =>
                    vms.ApplyGpuSettingsAsync(vmId, gpu.VramBytes, Sub(report, CreateSteps.GpuSettings), ct)).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Integration))
                await journal.RunStepAsync(op, CreateSteps.Integration, () => vms.ConfigureIntegrationServicesAsync(vmId, ct)).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Graphics))
            {
                if (gpu is null) journal.SkipStep(op, CreateSteps.Graphics, "No GPU");
                else await journal.RunStepAsync(op, CreateSteps.Graphics, () =>
                    gpus.ApplyAsync(vmId, gpu, r.GpuPercent, Sub(report, CreateSteps.Graphics), ct)).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Drivers))
            {
                if (gpu is null) journal.SkipStep(op, CreateSteps.Drivers, "No GPU");
                else if (r.GuestOs == GuestOs.Linux) journal.SkipStep(op, CreateSteps.Drivers, "Set up from the virtual machine's page after Linux is installed");
                else if (!r.AutoDeploy)
                {
                    manifests.MarkWaitingForWindows(vmId);
                    journal.SkipStep(op, CreateSteps.Drivers, "Waiting for Windows installation");
                }
                else
                    await journal.RunStepAsync(op, CreateSteps.Drivers, async () =>
                    {
                        var files = await drivers.EnumerateAsync(gpu, Sub(report, CreateSteps.Drivers), ct).ConfigureAwait(false);
                        await drivers.SyncOfflineAsync(vmId, gpu, files, Sub(report, CreateSteps.Drivers), ct).ConfigureAwait(false);
                    }, [r.VhdxPath]).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.Install))
            {
                if (r.AutoDeploy) await journal.RunStepAsync(op, CreateSteps.Install, () =>
                    StartWindowsAsync(vmId, snapshot.Host, r, Sub(report, CreateSteps.Install), ct)).ConfigureAwait(false);
                else if (!r.LinuxSilent) journal.SkipStep(op, CreateSteps.Install, "Not needed");
                else await journal.RunStepAsync(op, CreateSteps.Install, async () =>
                {
                    await InstallLinuxAsync(vmId, snapshot.Host, mediaFolder, Sub(report, CreateSteps.Install), ct).ConfigureAwait(false);
                    if (!r.KeepIso && r.LinuxImage is { } image && library.Find(image.Id) is { } saved) library.Remove(saved);
                }).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Pending(CreateSteps.GpuSetup))
            {
                if (r.AutoDeploy && gpu is not null) await journal.RunStepAsync(op, CreateSteps.GpuSetup, () =>
                    CheckWindowsGpuAsync(vmId, gpu, r, Sub(report, CreateSteps.GpuSetup), ct)).ConfigureAwait(false);
                else if (!r.LinuxSilent) journal.SkipStep(op, CreateSteps.GpuSetup, "Not needed");
                else await journal.RunStepAsync(op, CreateSteps.GpuSetup, () =>
                    SetUpLinuxGpuAsync(vmId, snapshot.Host, gpu, r, Sub(report, CreateSteps.GpuSetup), ct)).ConfigureAwait(false);
            }

            if (Pending(CreateSteps.Finish))
                await journal.RunStepAsync(op, CreateSteps.Finish, () => Task.CompletedTask).ConfigureAwait(false);

            journal.Complete(op, OperationState.Succeeded);
            return vmId;
        }
        catch (Exception ex)
        {
            throw await FailAsync(op, ex, started, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Starts the VM and waits for the installer to power it off, which is its only signal that it's done.</summary>
    private async Task InstallLinuxAsync(Guid vmId, HostInfo host, string folder, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        var vm = await vms.GetVmAsync(vmId, host, readGuest: false, ct).ConfigureAwait(false);
        // Resuming after the app closed: off with a full disk means it finished. Starting it would install again.
        var before = await linux.StatusAsync(vmId, ct).ConfigureAwait(false);
        if (vm.IsOff && ulong.Parse(before.DiskBytes, CultureInfo.InvariantCulture) < ProvenRules.GiB)
            await vms.SetPowerAsync(vmId, PowerAction.Start, ct: ct).ConfigureAwait(false);
        var started = DateTimeOffset.UtcNow;
        var expected = linux.ExpectedDiskBytes(folder);
        ulong written = 0;
        InstallerStep? step = null;
        using var stopWatching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = linux.WatchInstallerAsync(vmId, s => Volatile.Write(ref step, s), stopWatching.Token);
        while (true)
        {
            var status = await linux.StatusAsync(vmId, ct).ConfigureAwait(false);
            if (status.State == "Off") break;
            written = ulong.Parse(status.DiskBytes, CultureInfo.InvariantCulture);
            var minutes = (int)(DateTimeOffset.UtcNow - started).TotalMinutes;
            // The installer's own words when it reports them; otherwise what Hyper-V can see from outside.
            progress.Report(Volatile.Read(ref step) is { } now
                ? new ScriptProgress(now.Percent, $"{now.Text}. {minutes} min so far.")
                : new ScriptProgress(InstallProgress.Percent(written, expected), InstallProgress.Describe(vm.Name, written, expected, status.CpuUsage, minutes)));
            if (DateTimeOffset.UtcNow - started > LinuxInstallTimeout)
                throw new InvalidOperationException($"{vm.Name} is still installing after {LinuxInstallTimeout.TotalHours:0} hours, with {Format.Bytes(written)} written. Open it in Hyper-V to see what the installer is waiting for.");
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        await stopWatching.CancelAsync().ConfigureAwait(false);
        try { await watcher.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        log.LogInformation("{Vm} finished installing in {Minutes} min; disk {Bytes} bytes, estimate {Expected}",
            vm.Name, (int)(DateTimeOffset.UtcNow - started).TotalMinutes, written, expected);
        await linux.FinishAsync(vmId, folder, ct).ConfigureAwait(false);
    }

    private static readonly TimeSpan LinuxInstallTimeout = TimeSpan.FromHours(3);

    private static readonly TimeSpan WindowsFirstStartTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WindowsGpuTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GuestPollInterval = TimeSpan.FromSeconds(15);
    /// <summary>A PowerShell Direct connection to a guest that's still starting has no timeout of its own.</summary>
    private static readonly TimeSpan GuestAttemptTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Starts a Windows VM the app deployed and waits for its first start to finish, which restarts the guest along the way. It
    /// can't log in until the answer file has made the account, so failed attempts are expected. Not finishing doesn't undo the
    /// VM: the person can see what it's waiting for and answer it.
    /// </summary>
    private async Task StartWindowsAsync(Guid vmId, HostInfo host, CreateVmRequest r, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        var vm = await vms.GetVmAsync(vmId, host, readGuest: false, ct).ConfigureAwait(false);
        if (vm.IsOff) await vms.SetPowerAsync(vmId, PowerAction.Start, ct: ct).ConfigureAwait(false);
        if (r.AdminPassword is null)
        {
            _gpuSetupProblems[vmId] = "The app was restarted during Windows's first start, so it no longer has the password. Use Verify GPU on the virtual machine's page once Windows is up.";
            return;
        }

        var credential = new GuestCredential(r.AdminName!, r.AdminPassword);
        var started = DateTimeOffset.UtcNow;
        string? lastError = null;
        while (true)
        {
            progress.Report(new ScriptProgress(0, $"Windows is finishing its first start. {(int)(DateTimeOffset.UtcNow - started).TotalMinutes} min so far."));
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(GuestAttemptTimeout);
                if (await drivers.FirstStartFinishedAsync(vmId, credential, attempt.Token).ConfigureAwait(false))
                {
                    log.LogInformation("{Vm} finished its first start in {Minutes} min", r.Name, (int)(DateTimeOffset.UtcNow - started).TotalMinutes);
                    return;
                }
                lastError = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastError = ex.Message;
                log.LogDebug("{Vm} isn't ready yet: {Error}", r.Name, ex.Message);
            }

            if ((await vms.GetVmAsync(vmId, host, readGuest: false, ct).ConfigureAwait(false)).IsOff)
            {
                _gpuSetupProblems[vmId] = "It turned off during Windows's first start. Start it and connect to see why.";
                return;
            }
            if (DateTimeOffset.UtcNow - started > WindowsFirstStartTimeout)
            {
                log.LogWarning("{Vm} didn't finish its first start: {Error}", r.Name, lastError ?? "still in progress");
                _gpuSetupProblems[vmId] = $"Windows hasn't finished its first start after {WindowsFirstStartTimeout.TotalMinutes:0} minutes. Connect to see what it's waiting for.";
                return;
            }
            await Task.Delay(GuestPollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks the GPU in a Windows VM that has finished its first start. Windows may still be installing the device just after
    /// that, so it gets a few minutes, and the last answer is what's reported.
    /// </summary>
    private async Task CheckWindowsGpuAsync(Guid vmId, PartitionableGpu gpu, CreateVmRequest r, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        if (_gpuSetupProblems.ContainsKey(vmId)) return;
        if (r.AdminPassword is null)
        {
            _gpuSetupProblems[vmId] = "The app was restarted before it checked the GPU, so it no longer has the password. Use Verify GPU on the virtual machine's page.";
            return;
        }
        var credential = new GuestCredential(r.AdminName!, r.AdminPassword);
        var until = DateTimeOffset.UtcNow + WindowsGpuTimeout;
        while (true)
        {
            progress.Report(new ScriptProgress(0, $"Checking {gpu.FriendlyName} in Windows"));
            string problem;
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(GuestAttemptTimeout);
                var result = await drivers.VerifyAsync(vmId, gpu, credential, attempt.Token).ConfigureAwait(false);
                if (result.State == GuestGpuState.Working)
                {
                    log.LogInformation("{Vm}: {Result}", r.Name, result.Message);
                    return;
                }
                problem = result.Message;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                problem = ex.Message;
            }

            if (DateTimeOffset.UtcNow > until)
            {
                log.LogWarning("The GPU check in {Vm} failed: {Problem}", r.Name, problem);
                _gpuSetupProblems[vmId] = problem;
                return;
            }
            await Task.Delay(GuestPollInterval, ct).ConfigureAwait(false);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _gpuSetupProblems = new();

    /// <summary>Why a new VM's automatic GPU setup didn't finish, if it didn't. The VM itself is fine.</summary>
    public string? GpuSetupProblem(Guid vmId) => _gpuSetupProblems.GetValueOrDefault(vmId);

    /// <summary>
    /// The rest of an automatic Linux install: boots the new guest, finds it, and sets up its GPU with the account the
    /// install made. A failure here doesn't undo the VM, which works without a GPU and can be set up again from its page.
    /// </summary>
    private async Task SetUpLinuxGpuAsync(Guid vmId, HostInfo host, PartitionableGpu? gpu, CreateVmRequest r, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        try
        {
            if (gpu is null) return;
            if (r.AdminPassword is null)
                throw new InvalidOperationException("The app was restarted during the install, so it no longer has the password.");

            progress.Report(new ScriptProgress(0, $"Starting {r.Name}"));
            var vm = await vms.GetVmAsync(vmId, host, readGuest: false, ct).ConfigureAwait(false);
            if (vm.IsOff) await vms.SetPowerAsync(vmId, PowerAction.Start, ct: ct).ConfigureAwait(false);

            progress.Report(new ScriptProgress(1, $"Waiting for {r.Name} to reach the network"));
            var address = r.StaticIp?.Address ?? await linux.WaitForAddressAsync(vmId, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"{r.Name} didn't report its address. Check it's connected to a switch with DHCP.");
            profiles.Update(vmId, p => p with { LinuxAddress = address });

            var credential = new GuestCredential(r.AdminName!, r.AdminPassword);
            await WaitForSshAsync(address, progress, ct).ConfigureAwait(false);
            var setup = new SyncProgress<OperationProgress>(p => progress.Report(new ScriptProgress(
                (int)((p.StepNumber - 1 + p.Percent / 100.0) / p.StepCount * 95), p.Text)));
            var status = await linuxGuests.SetupPartitionedAsync(vm with { State = VmState.Running }, gpu, address, 22, credential, setup, ct).ConfigureAwait(false);
            if (!status.Working || !status.VulkanReady || !status.DesktopReady) _gpuSetupProblems[vmId] = status.Message;

            progress.Report(new ScriptProgress(97, $"Restarting {r.Name}"));
            await vms.SetPowerAsync(vmId, PowerAction.Shutdown, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Automatic GPU setup failed for {Vm}", r.Name);
            _gpuSetupProblems[vmId] = ex.Message;
            await vms.SetPowerAsync(vmId, PowerAction.TurnOff, ct: ct).ConfigureAwait(false);
        }
        await linux.ClearSerialAsync(vmId, ct).ConfigureAwait(false);
        await vms.SetPowerAsync(vmId, PowerAction.Start, ct: ct).ConfigureAwait(false);
    }

    private static async Task WaitForSshAsync(string address, IProgress<ScriptProgress> progress, CancellationToken ct)
    {
        progress.Report(new ScriptProgress(2, $"Waiting for SSH on {address}"));
        var until = DateTimeOffset.UtcNow.AddMinutes(5);
        while (true)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                await tcp.ConnectAsync(address, 22, attempt.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow > until) throw new InvalidOperationException($"SSH didn't answer on {address} after 5 minutes.", ex);
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Remove partially created virtual machine: deletes only what this run created.</summary>
    public async Task RollBackAsync(OperationRecord op, CancellationToken ct = default)
    {
        await CleanupMountsAsync(op).ConfigureAwait(false);
        if (op.Kind == OperationKinds.CreateVm)
        {
            await vms.RemoveArtifactsAsync(op.Created.VmId, op.Created.VhdxPaths, op.Created.Folders, ct).ConfigureAwait(false);
            if (op.Created.VmId is { } id)
            {
                manifests.DeleteMirror(id);
                manifests.ClearWaiting(id);
            }
        }
        journal.Complete(op, OperationState.RolledBack);
    }

    public void Abandon(OperationRecord op) => journal.Complete(op, OperationState.Abandoned);

    // ------------------------------------------------------------------ Modify

    /// <summary>
    /// Applies changes to an Off VM (R3). The caller handles Shut down / Turn off before and restart after.
    /// Switching or adding a GPU always ends with a mandatory driver sync.
    /// </summary>
    public async Task ApplyChangesAsync(VmInfo vm, InventorySnapshot snapshot, VmChangeRequest change,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var steps = new List<(string, string)>();
        if (change.ProcessorCount is not null || change.StartupMemoryBytes is not null) steps.Add(("resources", "Processor and memory"));
        var targetGpu = change.GpuChange is GpuChangeKind.SwitchGpu or GpuChangeKind.Add or GpuChangeKind.SetAllocation
            ? snapshot.Host.FindGpu(change.GpuInstancePath ?? vm.Gpu?.InstancePath)
            : snapshot.Host.FindGpu(vm.Gpu?.InstancePath);
        var needsGpuSettings = change.FixSettings || change.GpuChange is GpuChangeKind.SwitchGpu or GpuChangeKind.Add;
        if (needsGpuSettings && targetGpu is not null) steps.Add(("gpuSettings", "GPU-P settings"));
        if (change.GpuChange is GpuChangeKind.SetAllocation or GpuChangeKind.SwitchGpu or GpuChangeKind.Add) steps.Add(("graphics", "Graphics"));
        if (change.GpuChange == GpuChangeKind.Remove && change.RemoveDriverFilesWithGpu) steps.Add(("removeDrivers", "Remove copied driver files"));
        if (change.GpuChange == GpuChangeKind.Remove) steps.Add(("removeGpu", "Remove GPU"));
        // Mandatory after a GPU switch or add. A different vendor means a different package: the sync's manifest
        // diff removes the previous package's repo folders and loose files (only files the app copied).
        if (change.GpuChange is GpuChangeKind.SwitchGpu or GpuChangeKind.Add) steps.Add(("drivers", "Drivers"));

        var op = journal.Begin(OperationKinds.ModifyVm, $"Change {vm.Name}", vm.Id, vm.Name, steps,
            JsonSerializer.SerializeToNode(change, RequestJson) as JsonObject);
        var started = DateTimeOffset.UtcNow;
        var report = Reporter(op, progress);
        try
        {
            if (change.GpuChange is GpuChangeKind.SetAllocation or GpuChangeKind.SwitchGpu or GpuChangeKind.Add && targetGpu is null)
                throw new InvalidOperationException("The selected GPU isn't partitionable on this host.");

            foreach (var (name, _) in steps)
            {
                ct.ThrowIfCancellationRequested();
                var sub = Sub(report, name);
                switch (name)
                {
                    case "resources":
                        await journal.RunStepAsync(op, name, () =>
                            vms.SetResourcesAsync(vm.Id, change.ProcessorCount, change.StartupMemoryBytes, sub, ct)).ConfigureAwait(false);
                        break;
                    case "gpuSettings":
                        await journal.RunStepAsync(op, name, () =>
                            vms.ApplyGpuSettingsAsync(vm.Id, targetGpu!.VramBytes, sub, ct)).ConfigureAwait(false);
                        break;
                    case "graphics":
                        await journal.RunStepAsync(op, name, () =>
                            gpus.ApplyAsync(vm.Id, targetGpu!, change.GpuPercent, sub, ct)).ConfigureAwait(false);
                        break;
                    case "removeDrivers":
                        await journal.RunStepAsync(op, name, () => drivers.RemoveOfflineAsync(vm.Id, sub, ct),
                            Mounts(vm.DiskPath)).ConfigureAwait(false);
                        break;
                    case "removeGpu":
                        await journal.RunStepAsync(op, name, () => gpus.RemoveAsync(vm.Id, sub, ct)).ConfigureAwait(false);
                        break;
                    case "drivers":
                        await journal.RunStepAsync(op, name, async () =>
                        {
                            var files = await drivers.EnumerateAsync(targetGpu!, sub, ct).ConfigureAwait(false);
                            await drivers.SyncOfflineAsync(vm.Id, targetGpu!, files, sub, ct).ConfigureAwait(false);
                        }, Mounts(vm.DiskPath)).ConfigureAwait(false);
                        break;
                }
            }
            journal.Complete(op, OperationState.Succeeded);
        }
        catch (Exception ex)
        {
            throw await FailAsync(op, ex, started, ct).ConfigureAwait(false);
        }
    }

    /// <summary>VEN_xxxx of two instance paths.</summary>
    public static bool SameVendor(string a, string b)
    {
        static string Ven(string p)
        {
            var i = p.IndexOf("VEN_", StringComparison.OrdinalIgnoreCase);
            return i < 0 ? p : p.Substring(i, Math.Min(8, p.Length - i)).ToUpperInvariant();
        }
        return Ven(a) == Ven(b);
    }

    // ------------------------------------------------------------------ Driver sync

    /// <summary>
    /// Offline sync for an Off VM. Throws OperationFailedException; when its inner ScriptFailedException has
    /// category GuestUnreadable the UI offers the PowerShell Direct path.
    /// </summary>
    public async Task<DriverSyncResult> SyncDriversOfflineAsync(VmInfo vm, PartitionableGpu gpu,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.DriverSync, $"Sync drivers to {vm.Name}", vm.Id, vm.Name,
            [("enumerate", "Find host driver files"), ("copy", "Copy drivers (offline)")]);
        var started = DateTimeOffset.UtcNow;
        var report = Reporter(op, progress);
        try
        {
            var files = await journal.RunStepAsync(op, "enumerate", () => drivers.EnumerateAsync(gpu, Sub(report, "enumerate"), ct)).ConfigureAwait(false);
            var result = await journal.RunStepAsync(op, "copy", () => drivers.SyncOfflineAsync(vm.Id, gpu, files, Sub(report, "copy"), ct),
                Mounts(vm.DiskPath)).ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
            return result;
        }
        catch (Exception ex)
        {
            throw await FailAsync(op, ex, started, ct).ConfigureAwait(false);
        }
    }

    /// <summary>PowerShell Direct sync for a running VM. The guest must restart to finish.</summary>
    public async Task<DriverSyncResult> SyncDriversDirectAsync(VmInfo vm, PartitionableGpu gpu, GuestCredential credential,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.DriverSync, $"Sync drivers to {vm.Name} (PowerShell Direct)", vm.Id, vm.Name,
            [("enumerate", "Find host driver files"), ("copy", "Copy drivers (PowerShell Direct)")]);
        var started = DateTimeOffset.UtcNow;
        var report = Reporter(op, progress);
        try
        {
            var files = await journal.RunStepAsync(op, "enumerate", () => drivers.EnumerateAsync(gpu, Sub(report, "enumerate"), ct)).ConfigureAwait(false);
            var result = await journal.RunStepAsync(op, "copy", () => drivers.SyncDirectAsync(vm.Id, gpu, files, credential, Sub(report, "copy"), ct))
                .ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
            return result;
        }
        catch (Exception ex)
        {
            throw await FailAsync(op, ex, started, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ Recovery

    /// <summary>
    /// On launch: dismount anything an interrupted operation may have left mounted, then return those
    /// operations so the UI can offer Resume or Roll back.
    /// </summary>
    public async Task<IReadOnlyList<OperationRecord>> RecoverAsync(CancellationToken ct = default)
    {
        var interrupted = journal.Interrupted;
        foreach (var op in interrupted)
        {
            if (op.PossiblyMounted.Count == 0) continue;
            try
            {
                var r = await diagnostics.DismountAsync(op.PossiblyMounted, ct).ConfigureAwait(false);
                foreach (var x in r.Results) log.LogInformation("Recovery dismount {Path}: {State}", x.Path, x.State);
                journal.ClearMounted(op);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Recovery dismount failed for operation {Id}", op.Id);
            }
        }
        return interrupted;
    }

    // ------------------------------------------------------------------ helpers

    private async Task<OperationFailedException> FailAsync(OperationRecord op, Exception ex, DateTimeOffset started, CancellationToken ct)
    {
        await CleanupMountsAsync(op).ConfigureAwait(false);
        var cancelled = ex is OperationCanceledException;
        journal.Complete(op, cancelled ? OperationState.Cancelled : OperationState.Failed, ex.Message);
        log.LogError(ex, "Operation {Kind} {Title} failed", op.Kind, op.Title);

        Translation translation;
        if (cancelled)
            translation = new Translation("The operation was cancelled", "", null, null, null, null, []);
        else if (ex is ScriptFailedException sf && sf.Category is ScriptProtocol.Categories.VmNotOff or ScriptProtocol.Categories.GuestUnreadable
                     or ScriptProtocol.Categories.InvalidArgument or ScriptProtocol.Categories.NotFound or ScriptProtocol.Categories.DriverNotFound)
            translation = new Translation(sf.Error.Message, "", null, sf.Category, null, null, []);
        else
            translation = await diagnostics.ExplainAsync(ex, started, op.VmId, op.VmName, CancellationToken.None).ConfigureAwait(false);
        return new OperationFailedException(op, translation, ex);
    }

    private async Task CleanupMountsAsync(OperationRecord op)
    {
        if (op.PossiblyMounted.Count == 0) return;
        try
        {
            await diagnostics.DismountAsync(op.PossiblyMounted.Where(p => !string.IsNullOrEmpty(p)), CancellationToken.None).ConfigureAwait(false);
            journal.ClearMounted(op);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Dismount after failure failed for operation {Id}", op.Id);
        }
    }

    private static string[]? Mounts(string? path) => path is null ? null : [path];

    private static ulong? DriveFreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : (ulong)new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Action<string, ScriptProgress> Reporter(OperationRecord op, IProgress<OperationProgress>? progress) =>
        (step, p) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(s => s.Name == step) + 1, op.Steps.Count, p.Percent, p.Text));

    private static IProgress<ScriptProgress> Sub(Action<string, ScriptProgress> report, string step) =>
        new SyncProgress<ScriptProgress>(p => report(step, p));
}

/// <summary>Progress for the inline ProgressBar and step text: "Step 3 of 9 · Applying Windows".</summary>
public sealed record OperationProgress(OperationRecord? Operation, string StepName, int StepNumber, int StepCount, int Percent, string Text);

/// <summary>IProgress that invokes synchronously on the reporting thread (the UI marshals itself).</summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
