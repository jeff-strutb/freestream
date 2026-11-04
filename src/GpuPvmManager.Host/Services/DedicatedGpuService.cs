using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Core.Validation;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

/// <summary>
/// Dedicated GPUs (DDA): moves a GPU between the host and one VM, and installs the vendor driver in the guest
/// (Windows over PowerShell Direct; Linux through <see cref="LinuxGuestService"/>).
/// </summary>
public sealed class DedicatedGpuService(
    PowerShellRunner runner,
    OperationJournal journal,
    VmService vms,
    SettingsStore settings,
    CredentialStore credentials,
    DownloadService downloads,
    VendorDriverService vendors,
    GuestProfileStore profiles,
    AppPaths paths)
{
    /// <summary>Dedicates <paramref name="adapter"/> to the Off VM <paramref name="vm"/>.</summary>
    public async Task AttachAsync(VmInfo vm, DisplayAdapter adapter, HostInfo host, IReadOnlyList<VmInfo> all,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var hard = DdaRules.CheckAttach(adapter, vm, host, all).FirstOrDefault(m => m.Severity == Severity.Hard);
        if (hard is not null) throw new InvalidOperationException(hard.Message);

        var op = journal.Begin(OperationKinds.DedicateGpu, $"Dedicate {adapter.FriendlyName} to {vm.Name}", vm.Id, vm.Name,
            [("settings", "Virtual machine settings"), ("assign", "Assign the GPU")]);
        void Report(string step, ScriptProgress p) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(s => s.Name == step) + 1, op.Steps.Count, p.Percent, p.Text));
        try
        {
            // Remembered: once dismounted, Windows no longer reports the GPU's name or VRAM.
            settings.Update(s =>
            {
                var memos = new Dictionary<string, Core.Settings.DedicatedGpuMemo>(s.DedicatedGpus, StringComparer.OrdinalIgnoreCase)
                {
                    [adapter.LocationPath] = new(adapter.FriendlyName, adapter.PnpId, adapter.VramBytes),
                };
                return s with { DedicatedGpus = memos };
            });
            await journal.RunStepAsync(op, "settings", () =>
                vms.ApplyGpuSettingsAsync(vm.Id, adapter.VramBytes, new SyncProgress<ScriptProgress>(p => Report("settings", p)), ct, dedicated: true))
                .ConfigureAwait(false);
            await journal.RunStepAsync(op, "assign", () =>
                runner.RunAsync<DdaDto>(ScriptNames.SetDdaAssignment, new
                {
                    action = "attach",
                    vmId = vm.Id.ToString(),
                    pnpId = adapter.PnpId,
                    locationPath = adapter.LocationPath,
                    lowMmioBytes = Mapping.S(DdaRules.LowMmioBytes),
                    highMmioBytes = Mapping.S(MmioSizing.HighMmioBytes(adapter.VramBytes)),
                }, ScriptAccess.Write, new SyncProgress<ScriptProgress>(p => Report("assign", p)), ct)).ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
        }
        catch (Exception ex)
        {
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }

    /// <summary>Returns the GPU dedicated to the Off VM <paramref name="vm"/> to the host.</summary>
    public async Task DetachAsync(VmInfo vm, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var d = vm.Dedicated ?? throw new InvalidOperationException($"{vm.Name} has no dedicated GPU.");
        var op = journal.Begin(OperationKinds.ReturnGpu, $"Return {d.FriendlyName} to the host", vm.Id, vm.Name, [("unassign", "Return the GPU")]);
        try
        {
            await journal.RunStepAsync(op, "unassign", () =>
                runner.RunAsync<DdaDto>(ScriptNames.SetDdaAssignment, new { action = "detach", vmId = vm.Id.ToString(), locationPath = d.LocationPath },
                    ScriptAccess.Write, new SyncProgress<ScriptProgress>(p => progress?.Report(new OperationProgress(op, "unassign", 1, 1, p.Percent, p.Text))), ct))
                .ConfigureAwait(false);
            journal.Complete(op, OperationState.Succeeded);
        }
        catch (Exception ex)
        {
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Downloads (or takes) the vendor package, extracts it on the host and installs it in the running Windows guest
    /// with pnputil. The guest is a client SKU, so the signed package installs as it is.
    /// </summary>
    public async Task<GuestInstallDto> InstallWindowsGuestDriverAsync(VmInfo vm, DisplayAdapter adapter, GuestCredential credential,
        string? localPackagePath, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var op = journal.Begin(OperationKinds.GuestDriver, $"Install the {adapter.FriendlyName} driver in {vm.Name}", vm.Id, vm.Name,
            [("download", "Download the driver"), ("extract", "Extract the package"), ("install", "Install in the guest")]);
        void Report(string step, int pct, string text) => progress?.Report(new OperationProgress(op, step,
            op.Steps.FindIndex(s => s.Name == step) + 1, op.Steps.Count, pct, text));
        try
        {
            DriverRelease? release = null;
            var package = await journal.RunStepAsync(op, "download", async () =>
            {
                if (localPackagePath is not null) return localPackagePath;
                var check = await vendors.CheckAsync(adapter, ct).ConfigureAwait(false);
                release = check.Latest ?? throw new InvalidOperationException(check.Unavailable ?? "No driver found.");
                return await downloads.DownloadAsync(release.DownloadUrl, release.FileName, release.Referer,
                    new SyncProgress<DownloadProgress>(p => Report("download", p.Percent, $"Downloading: {p.Received / 1048576} of {(p.Total ?? 0) / 1048576} MB")),
                    ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

            var x = await journal.RunStepAsync(op, "extract", async () =>
            {
                string? sevenZip = null;
                if (!File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe")))
                    sevenZip = await downloads.DownloadAsync(VendorDriverService.SevenZipMsiUrl, "7z2409-x64.msi", ct: ct).ConfigureAwait(false);
                return await runner.RunAsync<ExtractDto>(ScriptNames.InstallHostDriver, new
                {
                    action = "extract",
                    packagePath = package,
                    destination = Path.Combine(paths.Downloads, "extract", Path.GetFileNameWithoutExtension(package)),
                    sevenZipMsi = sevenZip,
                    pnpId = adapter.PnpId,
                }, ScriptAccess.Write, new SyncProgress<ScriptProgress>(p => Report("extract", p.Percent, p.Text)), ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

            var folders = new[] { x.DisplayInf, x.AudioInf }.Concat(x.ComponentInfs)
                .Where(f => !string.IsNullOrEmpty(f)).Select(f => Path.GetDirectoryName(f!)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var result = await journal.RunStepAsync(op, "install", () =>
                runner.RunAsync<GuestInstallDto>(ScriptNames.InstallGuestDriverDirect, new
                {
                    vmId = vm.Id.ToString(),
                    credentialBlob = credentials.ProtectForScript(credential),
                    folders,
                }, ScriptAccess.Write, new SyncProgress<ScriptProgress>(p => Report("install", p.Percent, p.Text)), ct)).ConfigureAwait(false);
            profiles.Update(vm.Id, p => p with { GuestVendorDriver = release?.Version ?? x.DriverVersion });
            journal.Complete(op, OperationState.Succeeded);
            return result;
        }
        catch (Exception ex)
        {
            journal.Complete(op, ex is OperationCanceledException ? OperationState.Cancelled : OperationState.Failed, ex.Message);
            throw;
        }
    }
}
