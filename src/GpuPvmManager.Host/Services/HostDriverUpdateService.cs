using System.Text.Json;
using System.Text.Json.Nodes;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

public enum RestartKind
{
    /// <summary>Restart into the firmware: the person turns Secure Boot off.</summary>
    FirmwareSecureBootOff,
    /// <summary>An ordinary restart so test signing takes effect.</summary>
    Normal,
    /// <summary>Restart into the firmware: the person turns Secure Boot back on.</summary>
    FirmwareSecureBootOn,
}

/// <summary>Where a host driver update stopped: waiting for a restart, finished, or with VMs left to update.</summary>
public sealed record HostDriverUpdateState(
    OperationRecord Operation,
    RestartKind? Restart,
    string? Notice,
    IReadOnlyList<Guid> VmsToSync,
    bool Finished,
    string? InstalledDriverVersion);

/// <summary>
/// The host GPU driver update (spec-changes "Host GPU driver updates"): AMD-Driver-on-Windows-Server-2025.md as one
/// journaled operation. Restarts are steps: the state before each is saved, the app relaunches at the next sign-in and
/// continues where it stopped. Turning Secure Boot off and on is the only thing the person does by hand.
/// </summary>
public sealed class HostDriverUpdateService(
    PowerShellRunner runner,
    OperationJournal journal,
    DownloadService downloads,
    InventoryService inventory,
    AppPaths paths,
    ILogger<HostDriverUpdateService> log)
{
    public const string ResumeArgument = "--resume-driver-update";

    private static readonly JsonSerializerOptions Json = new(ScriptProtocol.JsonOptions);

    /// <summary>A driver update the app restarted for, if any.</summary>
    public OperationRecord? Pending =>
        journal.AwaitingRestart.FirstOrDefault(o => o.Kind == OperationKinds.HostDriverUpdate) ??
        journal.Interrupted.FirstOrDefault(o => o.Kind == OperationKinds.HostDriverUpdate);

    public OperationRecord Begin(DisplayAdapter adapter, DriverRelease? release, string? localPackagePath)
    {
        if (release is null && localPackagePath is null) throw new ArgumentException("A release or a package is needed.");
        var request = new JsonObject
        {
            ["pnpId"] = adapter.PnpId,
            ["friendlyName"] = adapter.FriendlyName,
            ["vendor"] = adapter.Vendor.ToString(),
            ["version"] = release?.Version ?? "",
            ["downloadUrl"] = release?.DownloadUrl,
            ["referer"] = release?.Referer,
            ["fileName"] = release?.FileName,
            ["packagePath"] = localPackagePath,
        };
        var title = release is null ? $"Update the {adapter.FriendlyName} driver" : $"Update the {adapter.FriendlyName} driver to {release.Version}";
        return journal.Begin(OperationKinds.HostDriverUpdate, title, null, null, HostDriverSteps.All, request);
    }

    /// <summary>The app relaunched after a restart: continue the operation.</summary>
    public void Resume(OperationRecord op) => journal.ResumeAfterRestart(op);

    /// <summary>
    /// Runs steps until the next restart, the end, or the VM sync. <paramref name="stopVms"/> is asked to shut down the
    /// VMs that would be affected (a host restart or a driver install) and returns false if the person declines.
    /// </summary>
    public async Task<HostDriverUpdateState> RunAsync(OperationRecord op,
        Func<IReadOnlyList<VmInfo>, Task<bool>> stopVms,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var r = op.Request ?? throw new InvalidOperationException("The update has no request.");
        var pnpId = r["pnpId"]!.GetValue<string>();
        string? notice = null;

        void Report(string step, int pct, string text) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(s => s.Name == step) + 1, op.Steps.Count, pct, text));
        IProgress<ScriptProgress> Sub(string step) => new SyncProgress<ScriptProgress>(p => Report(step, p.Percent, p.Text));
        bool Pending(string step) => op.Steps.First(s => s.Name == step).State is StepState.Pending or StepState.Failed or StepState.Running;
        bool Patched() => r["patched"]?.GetValue<bool>() ?? false;

        try
        {
            if (Pending(HostDriverSteps.Download))
                await journal.RunStepAsync(op, HostDriverSteps.Download, async () =>
                {
                    if (r["packagePath"]?.GetValue<string>() is { Length: > 0 } local && File.Exists(local)) return;
                    var path = await downloads.DownloadAsync(r["downloadUrl"]!.GetValue<string>(), r["fileName"]!.GetValue<string>(),
                        r["referer"]?.GetValue<string>(),
                        new SyncProgress<DownloadProgress>(p => Report(HostDriverSteps.Download, p.Percent,
                            $"Downloading: {p.Received / 1048576} of {(p.Total ?? 0) / 1048576} MB")), ct).ConfigureAwait(false);
                    journal.Save(op, _ => r["packagePath"] = path);
                }).ConfigureAwait(false);

            if (Pending(HostDriverSteps.Extract))
                await journal.RunStepAsync(op, HostDriverSteps.Extract, async () =>
                {
                    string? sevenZip = null;
                    var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
                    if (!File.Exists(exe))
                        sevenZip = await downloads.DownloadAsync(VendorDriverService.SevenZipMsiUrl, "7z2409-x64.msi", ct: ct).ConfigureAwait(false);
                    var dest = Path.Combine(paths.Downloads, "extract", Path.GetFileNameWithoutExtension(r["packagePath"]!.GetValue<string>()));
                    var x = await runner.RunAsync<ExtractDto>(ScriptNames.InstallHostDriver, new
                    {
                        action = "extract",
                        packagePath = r["packagePath"]!.GetValue<string>(),
                        destination = dest,
                        sevenZipMsi = sevenZip,
                        pnpId,
                    }, ScriptAccess.Write, Sub(HostDriverSteps.Extract), ct).ConfigureAwait(false);
                    var snap = await inventory.LoadAsync(includeDrivers: false, ct).ConfigureAwait(false);
                    var patch = snap.Host.IsServerSku && x.RestrictedInfs.Length > 0;
                    journal.Save(op, _ =>
                    {
                        r["extract"] = JsonSerializer.SerializeToNode(x, Json);
                        r["patched"] = patch;
                    });
                    // The proven procedure installs amdogl/amdocl/amdvlk only when atio6axx.dll isn't in the display package.
                    if (x.DisplayHasOpenGl) journal.Save(op, _ => r["components"] = new JsonArray());
                    else journal.Save(op, _ => r["components"] = JsonSerializer.SerializeToNode(x.ComponentInfs, Json));
                }).ConfigureAwait(false);

            var extract = r["extract"]!.Deserialize<ExtractDto>(Json)!;
            if (!Patched())
                foreach (var s in HostDriverSteps.OnlyWhenPatched)
                    if (Pending(s)) journal.SkipStep(op, s, "The package installs signed on this host.");

            if (Pending(HostDriverSteps.Patch))
                await journal.RunStepAsync(op, HostDriverSteps.Patch, () =>
                    runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "patch", infs = extract.RestrictedInfs },
                        ScriptAccess.Write, Sub(HostDriverSteps.Patch), ct)).ConfigureAwait(false);

            if (Pending(HostDriverSteps.SecureBootOff))
            {
                var status = await StatusAsync(ct).ConfigureAwait(false);
                journal.Save(op, _ => r["secureBootWasOn"] ??= status.SecureBoot == true);
                if (status.SecureBoot == true)
                {
                    if (!await StopForRestartAsync(stopVms, ct).ConfigureAwait(false))
                        return State(op, null, "The update is paused until the virtual machines can be shut down.");
                    await journal.RunStepAsync(op, HostDriverSteps.SecureBootOff, () =>
                        runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "suspendBitLocker" }, ScriptAccess.Write, ct: ct)).ConfigureAwait(false);
                    return State(op, RestartKind.FirmwareSecureBootOff, null);
                }
                journal.SkipStep(op, HostDriverSteps.SecureBootOff, "Secure Boot was already off.");
            }

            if (Pending(HostDriverSteps.TestSigningOn))
            {
                var status = await StatusAsync(ct).ConfigureAwait(false);
                if (status.SecureBoot == true)
                    return State(op, RestartKind.FirmwareSecureBootOff,
                        "Secure Boot is still on. Restart into the firmware and turn it off; Windows can't turn test signing on while it's on.");
                if (status.TestSigningEffective)
                    journal.SkipStep(op, HostDriverSteps.TestSigningOn, "Test signing was already in effect.");
                else
                {
                    if (!await StopForRestartAsync(stopVms, ct).ConfigureAwait(false))
                        return State(op, null, "The update is paused until the virtual machines can be shut down.");
                    await journal.RunStepAsync(op, HostDriverSteps.TestSigningOn, () =>
                        runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "enterTestMode" }, ScriptAccess.Write, ct: ct)).ConfigureAwait(false);
                    return State(op, RestartKind.Normal, null);
                }
            }

            string? installedVersion = null;
            if (Pending(HostDriverSteps.Install))
            {
                if (Patched())
                {
                    var status = await StatusAsync(ct).ConfigureAwait(false);
                    if (!status.TestSigningEffective)
                        return State(op, RestartKind.Normal, "Test signing isn't in effect yet. Restart once more, and check for the Test Mode text in the corner of the desktop.");
                }
                // Installing resets the GPU: VMs partitioned on it must be off.
                var snap = await inventory.LoadAsync(includeDrivers: false, ct).ConfigureAwait(false);
                var users = snap.Vms.Where(v => v.IsRunning && v.Gpu is not null &&
                    string.Equals(Core.Rules.PnpIdConverter.FromInstancePath(v.Gpu.InstancePath), pnpId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (users.Count > 0 && !await stopVms(users).ConfigureAwait(false))
                    return State(op, null, "The update is paused until the virtual machines using this GPU are shut down.");

                var result = await journal.RunStepAsync(op, HostDriverSteps.Install, () =>
                    runner.RunAsync<HostInstallDto>(ScriptNames.InstallHostDriver, new
                    {
                        action = "install",
                        displayInf = extract.DisplayInf,
                        audioInf = extract.AudioInf,
                        componentInfs = r["components"]!.Deserialize<string[]>(Json) ?? [],
                        pnpId,
                    }, ScriptAccess.Write, Sub(HostDriverSteps.Install), ct)).ConfigureAwait(false);
                if (!string.Equals(result.Status, "OK", StringComparison.OrdinalIgnoreCase))
                    log.LogWarning("After install {Gpu} reports {Status}", result.FriendlyName, result.Status);
                installedVersion = result.DriverVersion;
                journal.Save(op, _ => r["installedVersion"] = result.DriverVersion);
                if (!string.Equals(result.Status, "OK", StringComparison.OrdinalIgnoreCase))
                    notice = $"{result.FriendlyName} reports {result.Status} after the install. A restart usually finishes it.";
            }

            if (Pending(HostDriverSteps.LeaveTestMode))
            {
                await journal.RunStepAsync(op, HostDriverSteps.LeaveTestMode, () =>
                    runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "leaveTestMode" }, ScriptAccess.Write, ct: ct)).ConfigureAwait(false);
                var wasOn = r["secureBootWasOn"]?.GetValue<bool>() ?? false;
                return State(op, wasOn ? RestartKind.FirmwareSecureBootOn : RestartKind.Normal, notice);
            }

            if (Pending(HostDriverSteps.Finish))
            {
                var f = await journal.RunStepAsync(op, HostDriverSteps.Finish, async () =>
                {
                    var res = await runner.RunAsync<FinishDto>(ScriptNames.InstallHostDriver, new { action = "finish" }, ScriptAccess.Write, ct: ct).ConfigureAwait(false);
                    await runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "unregisterResume" }, ScriptAccess.Write, ct: ct).ConfigureAwait(false);
                    return res;
                }).ConfigureAwait(false);
                var wasOn = r["secureBootWasOn"]?.GetValue<bool>() ?? false;
                if (wasOn && f.SecureBoot != true)
                    notice = "Secure Boot is still off. Restart into the firmware and turn it back on when convenient.";
            }

            if (Pending(HostDriverSteps.SyncVms))
            {
                var snap = await inventory.LoadAsync(includeDrivers: true, ct).ConfigureAwait(false);
                var vms = snap.Vms.Where(v => v.Gpu is not null &&
                    string.Equals(Core.Rules.PnpIdConverter.FromInstancePath(v.Gpu.InstancePath), pnpId, StringComparison.OrdinalIgnoreCase))
                    .Select(v => v.Id).ToList();
                if (vms.Count == 0)
                {
                    journal.SkipStep(op, HostDriverSteps.SyncVms, "No virtual machine is partitioned on this GPU.");
                    journal.Complete(op, OperationState.Succeeded);
                    return new HostDriverUpdateState(op, null, notice, [], true, installedVersion ?? r["installedVersion"]?.GetValue<string>());
                }
                return new HostDriverUpdateState(op, null, notice, vms, false, installedVersion ?? r["installedVersion"]?.GetValue<string>());
            }

            journal.Complete(op, OperationState.Succeeded);
            return new HostDriverUpdateState(op, null, notice, [], true, r["installedVersion"]?.GetValue<string>());
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Host driver update failed");
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }

    /// <summary>The VMs were synced (or the person chose to do it later).</summary>
    public void FinishSync(OperationRecord op, string? detail = null)
    {
        if (op.Steps.First(s => s.Name == HostDriverSteps.SyncVms).State is not StepState.Done)
            journal.SkipStep(op, HostDriverSteps.SyncVms, detail);
        journal.Complete(op, OperationState.Succeeded);
    }

    /// <summary>Registers the relaunch at the next sign-in, records the pause, then restarts the host.</summary>
    public async Task RestartAsync(OperationRecord op, RestartKind kind, CancellationToken ct = default)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The app's path is unknown.");
        await runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "registerResume", exePath = exe, arguments = ResumeArgument },
            ScriptAccess.Write, ct: ct).ConfigureAwait(false);
        journal.AwaitRestart(op);
        await runner.RunRawAsync(ScriptNames.InstallHostDriver, new { action = "restart", firmware = kind != RestartKind.Normal, delaySeconds = 5 },
            ScriptAccess.Write, ct: ct).ConfigureAwait(false);
    }

    public Task<HostSigningStatusDto> StatusAsync(CancellationToken ct = default) =>
        runner.RunAsync<HostSigningStatusDto>(ScriptNames.InstallHostDriver, new { action = "status" }, ScriptAccess.Read, ct: ct);

    /// <summary>A host restart turns off every running VM (GPU VMs use AutomaticStopAction TurnOff): shut them down first.</summary>
    private async Task<bool> StopForRestartAsync(Func<IReadOnlyList<VmInfo>, Task<bool>> stopVms, CancellationToken ct)
    {
        var snap = await inventory.LoadAsync(includeDrivers: false, ct).ConfigureAwait(false);
        var running = snap.Vms.Where(v => v.State is not VmState.Off).ToList();
        return running.Count == 0 || await stopVms(running).ConfigureAwait(false);
    }

    private static HostDriverUpdateState State(OperationRecord op, RestartKind? restart, string? notice) =>
        new(op, restart, notice, [], false, null);
}
