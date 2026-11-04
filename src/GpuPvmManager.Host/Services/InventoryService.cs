using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Host.Services;

public sealed record InventorySnapshot(HostInfo Host, IReadOnlyList<VmInfo> Vms, DateTimeOffset ReadUtc);

/// <summary>Reads live host + VM state. Hyper-V is always the source of truth; nothing is cached across loads except driver info.</summary>
public sealed class InventoryService(HostInventoryService hosts, VmService vms, SettingsStore settings)
{
    public async Task<InventorySnapshot> LoadAsync(bool includeDrivers = true, CancellationToken ct = default)
    {
        // Each is its own PowerShell process that loads the Hyper-V module, so neither waits for the other.
        var readVms = vms.ReadVmsAsync(ct);
        var host = await hosts.GetHostAsync(includeDrivers, ct).ConfigureAwait(false);
        var list = vms.ToVms(await readVms.ConfigureAwait(false), host);
        host = HostInventoryService.WithCommitted(host, list);
        return new InventorySnapshot(host, list, DateTimeOffset.UtcNow);
    }

    public async Task<VmInfo> LoadVmAsync(Guid vmId, HostInfo host, bool readGuest, CancellationToken ct = default) =>
        await vms.GetVmAsync(vmId, host, readGuest, ct).ConfigureAwait(false);

    /// <summary>
    /// Host driver update detection: compares each GPU's driver version with the versions recorded at the last
    /// launch, then records the current ones.
    /// </summary>
    public IReadOnlyList<DriverChange> DetectDriverChanges(HostInfo host)
    {
        var s = settings.Current;
        var changes = DriverChangeDetector.Detect(s.LastSeenDriverVersions, host.Gpus);
        var updated = new Dictionary<string, string>(s.LastSeenDriverVersions, StringComparer.OrdinalIgnoreCase);
        foreach (var g in host.Gpus.Where(g => !string.IsNullOrEmpty(g.DriverVersion)))
            updated[g.PnpId] = g.DriverVersion;
        if (!updated.OrderBy(k => k.Key).SequenceEqual(s.LastSeenDriverVersions.OrderBy(k => k.Key)))
            settings.Save(s with { LastSeenDriverVersions = updated });
        return changes;
    }

    /// <summary>VMs with an adapter on the changed GPU that aren't Up to date.</summary>
    public static IReadOnlyList<VmInfo> VmsNeedingSync(InventorySnapshot snap, DriverChange change) =>
        snap.Vms.Where(v => v.Gpu is not null &&
                            snap.Host.FindGpu(v.Gpu.InstancePath) is { } g &&
                            string.Equals(g.PnpId, change.PnpId, StringComparison.OrdinalIgnoreCase) &&
                            v.DriverStatus != DriverSyncStatus.UpToDate)
                .ToList();
}
