using System.Diagnostics;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

public enum PowerAction { Start, Shutdown, TurnOff, DeleteSavedState, WaitHeartbeat }

/// <summary>List, read, start/stop and change VMs: processors, memory, MMIO, firmware, TPM.</summary>
public sealed class VmService(PowerShellRunner runner, ManifestStore manifests, SettingsStore settings, GuestProfileStore profiles)
{
    public async Task<IReadOnlyList<VmInfo>> GetVmsAsync(HostInfo host, CancellationToken ct = default) =>
        ToVms(await ReadVmsAsync(ct).ConfigureAwait(false), host);

    /// <summary>The Hyper-V read alone, so it can run alongside the host read.</summary>
    public Task<VmInventoryDto> ReadVmsAsync(CancellationToken ct = default) =>
        runner.RunAsync<VmInventoryDto>(ScriptNames.GetVmInventory, new { vmId = (string?)null }, ScriptAccess.Read, ct: ct);

    public IReadOnlyList<VmInfo> ToVms(VmInventoryDto dto, HostInfo host) =>
        dto.Vms.Select(v => ToVmInfo(v, host, guestManifest: null, guestReadAttempted: false)).ToList();

    /// <summary>
    /// One VM. When the VM is Off and <paramref name="readGuest"/> is set, the guest manifest is read from the
    /// VHDX (read-only mount) to confirm driver status; otherwise the host mirror is used.
    /// </summary>
    public async Task<VmInfo> GetVmAsync(Guid id, HostInfo host, bool readGuest, CancellationToken ct = default)
    {
        var dto = await runner.RunAsync<VmInventoryDto>(ScriptNames.GetVmInventory, new { vmId = id.ToString() },
            ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        var v = dto.Vms.Single();

        DriverManifest? guest = null;
        var attempted = false;
        if (readGuest && VmStateParser.Parse(v.State) == VmState.Off && v.GpuAdapters.Length > 0 && v.DiskPath is not null)
        {
            attempted = true;
            try
            {
                var r = await runner.RunAsync<ReadManifestDto>(ScriptNames.SyncGpuDriverOffline,
                    new { mode = "readManifest", vmId = id.ToString() }, ScriptAccess.Write, ct: ct).ConfigureAwait(false);
                guest = r.WindowsFound ? DriverManifest.Parse(r.ManifestJson) : null;
                if (guest is null && r.WindowsFound)
                    guest = AdoptExternalSync(v, host, r.GuestRepoFolders ?? []);
                if (guest is not null) manifests.WriteMirror(id, guest);
            }
            catch (ScriptFailedException)
            {
                // Locked volume, disk in use, VM started meanwhile: fall back to the host mirror.
                attempted = false;
            }
        }
        return ToVmInfo(v, host, guest, attempted);
    }

    /// <summary>
    /// A VM synced by the original scripts has the host's package folder in HostDriverStore but no manifest.
    /// When the folder for the host's current driver is present, record that on the host (not in the guest)
    /// so the VM reads as Up to date with no changes made to it.
    /// </summary>
    private static DriverManifest? AdoptExternalSync(VmDto v, HostInfo host, string[] guestRepoFolders)
    {
        var adapter = v.GpuAdapters.FirstOrDefault();
        var gpu = host.FindGpu(adapter?.InstancePath);
        if (gpu is null || string.IsNullOrEmpty(gpu.DriverPackageFolder)) return null;
        if (!guestRepoFolders.Contains(gpu.DriverPackageFolder, StringComparer.OrdinalIgnoreCase)) return null;
        return new DriverManifest
        {
            GpuPnpId = gpu.PnpId,
            FriendlyName = gpu.FriendlyName,
            DriverVersion = gpu.DriverVersion,
            DriverDate = gpu.DriverDate.ToString("yyyy-MM-dd"),
            InfName = gpu.InfName,
            RepoFolders = [gpu.DriverPackageFolder],
            LooseFiles = [],
            SyncedUtc = DateTimeOffset.UtcNow,
            Method = ManifestMethods.External,
            AppVersion = typeof(VmService).Assembly.GetName().Version?.ToString() ?? "",
        };
    }

    private VmInfo ToVmInfo(VmDto v, HostInfo host, DriverManifest? guestManifest, bool guestReadAttempted)
    {
        var id = Guid.Parse(v.Id);
        var state = VmStateParser.Parse(v.State);
        var adapter = v.GpuAdapters.FirstOrDefault();
        GpuAssignment? gpu = null;
        PartitionableGpu? hostGpu = null;
        if (adapter is not null)
        {
            hostGpu = host.FindGpu(adapter.InstancePath);
            var values = Mapping.ToLimits(adapter.Limits);
            var pct = GpuAllocation.DerivePercent(values.OptimalVram, hostGpu?.Limits.MaxVram ?? 0);
            gpu = new GpuAssignment(adapter.InstancePath, pct, values);
        }

        var manifest = guestManifest ?? manifests.ReadMirror(id);
        // Readable = we either read the guest or have a mirror; with neither, an Off VM was never synced by
        // this app, while a running/locked VM simply can't be checked.
        var readable = guestReadAttempted || manifest is not null || state == VmState.Off;
        var driver = DriverSyncEvaluator.Evaluate(adapter is not null, hostGpu, manifest, readable, manifests.IsWaitingForWindows(id));

        var info = new VmInfo(id, v.Name, state, v.Generation, v.Version,
            v.ProcessorCount, v.MemoryStartupBytes, v.DynamicMemory,
            v.LowMmioBytes, v.HighMmioBytes, v.GuestControlledCacheTypes,
            v.AutomaticStopAction, v.CheckpointType, gpu, driver, [])
        {
            AssignedMemoryBytes = v.MemoryAssignedBytes,
            DiskPath = v.DiskPath,
            ConfigurationPath = v.Path,
            SecureBootEnabled = v.SecureBoot,
            TpmEnabled = v.TpmEnabled,
            GuestServiceInterfaceEnabled = v.GuestServiceInterface,
            IntegrationServices = (v.IntegrationServices ?? []).Select(s => new IntegrationServiceState(s.Key, s.Name, s.Enabled)).ToList(),
            Manifest = manifest,
            SecureBootTemplate = v.SecureBootTemplate ?? "",
            GuestOs = profiles.Resolve(id, v.SecureBootTemplate ?? ""),
            Dedicated = v.DedicatedDevices is { Length: > 0 } dd
                ? new DedicatedGpu(dd[0].LocationPath, dd[0].InstanceId,
                    host.FindAdapter(dd[0].LocationPath)?.FriendlyName ?? dd[0].Name ?? dd[0].LocationPath)
                : null,
        };
        return info with { Issues = ComplianceChecker.Check(info, host) };
    }

    public Task<PowerStateDto> SetPowerAsync(Guid vmId, PowerAction action, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default) =>
        runner.RunAsync<PowerStateDto>(ScriptNames.SetVmPowerState, new
        {
            vmId = vmId.ToString(),
            action = action switch
            {
                PowerAction.Start => "start",
                PowerAction.Shutdown => "shutdown",
                PowerAction.TurnOff => "turnoff",
                PowerAction.DeleteSavedState => "deleteSavedState",
                PowerAction.WaitHeartbeat => "waitHeartbeat",
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            },
            timeoutSeconds = action == PowerAction.WaitHeartbeat ? 300 : settings.Current.ShutdownTimeoutSeconds,
        }, ScriptAccess.Write, progress, ct);

    /// <summary>Processors and/or startup memory. VM must be Off (R3).</summary>
    public Task SetResourcesAsync(Guid vmId, int? processorCount, ulong? startupMemoryBytes,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default) =>
        runner.RunRawAsync(ScriptNames.SetVmResources, new
        {
            vmId = vmId.ToString(),
            processorCount,
            startupMemoryBytes = startupMemoryBytes is { } m ? Mapping.S(m) : null,
        }, ScriptAccess.Write, progress, ct);

    private static string[] R13Keys => ProvenRules.DisabledIntegrationServices.Select(s => s.Key).ToArray();

    /// <summary>R5 + R6 for the GPU's VRAM, plus R13 integration services. VM must be Off (R3).</summary>
    public Task ApplyGpuSettingsAsync(Guid vmId, ulong vramBytes, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default,
        bool dedicated = false) =>
        runner.RunRawAsync(ScriptNames.SetVmResources, new
        {
            vmId = vmId.ToString(),
            gpuSettings = new
            {
                highMmioBytes = Mapping.S(MmioSizing.HighMmioBytes(vramBytes)),
                lowMmioBytes = Mapping.S(dedicated ? DdaRules.LowMmioBytes : ProvenRules.LowMmioBytes),
                disableIntegrationKeys = R13Keys,
            },
        }, ScriptAccess.Write, progress, ct);

    /// <summary>Create step 3: New-VM -Generation 2, Set-VMProcessor -Count, dynamic memory off.</summary>
    public async Task<Guid> CreateAsync(string name, string folder, string vhdxPath, ulong startupMemoryBytes, int processorCount,
        string? switchName, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<NewVmDto>(ScriptNames.NewGpuVm, new
        {
            step = "vm",
            name,
            path = folder,
            vhdxPath,
            memoryStartupBytes = Mapping.S(startupMemoryBytes),
            processorCount,
            switchName,
        }, ScriptAccess.Write, ct: ct).ConfigureAwait(false);
        return Guid.Parse(r.VmId);
    }

    /// <summary>Create step 4: Secure Boot (MicrosoftWindows), local key protector, vTPM; for a manual install the DVD first in boot order.</summary>
    public Task ConfigureFirmwareAsync(Guid vmId, string? isoPath, GuestOs guestOs = GuestOs.Windows, bool secureBoot = true, CancellationToken ct = default) =>
        runner.RunRawAsync(ScriptNames.NewGpuVm, new
        {
            step = "firmware",
            vmId = vmId.ToString(),
            isoPath,
            secureBootTemplate = guestOs == GuestOs.Linux ? "MicrosoftUEFICertificateAuthority" : "MicrosoftWindows",
            secureBoot,
        }, ScriptAccess.Write, ct: ct);

    /// <summary>
    /// Create step 6 (R13): turns off Time Synchronization, Data Exchange, Backup (VSS) and Guest Service Interface.
    /// Shutdown and Heartbeat stay on.
    /// </summary>
    public Task ConfigureIntegrationServicesAsync(Guid vmId, CancellationToken ct = default) =>
        runner.RunRawAsync(ScriptNames.NewGpuVm, new { step = "integration", vmId = vmId.ToString(), disableKeys = R13Keys },
            ScriptAccess.Write, ct: ct);

    /// <summary>Deletes only the listed items (what a failed Create run created).</summary>
    public Task<RemovedDto> RemoveArtifactsAsync(Guid? vmId, IEnumerable<string> vhdxPaths, IEnumerable<string> folders, CancellationToken ct = default) =>
        runner.RunAsync<RemovedDto>(ScriptNames.RemoveVmArtifacts, new
        {
            vmId = vmId?.ToString(),
            vhdxPaths = vhdxPaths.ToArray(),
            folders = folders.ToArray(),
        }, ScriptAccess.Write, ct: ct);

    /// <summary>Opens Virtual Machine Connection (vmconnect.exe localhost &lt;name&gt;).</summary>
    public static void Connect(string vmName)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "vmconnect.exe");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("localhost");
        psi.ArgumentList.Add(vmName);
        Process.Start(psi);
    }
}
