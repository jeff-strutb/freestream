using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Validation;

namespace GpuPvmManager.Core.Rules;

/// <summary>Dedicated GPUs (Discrete Device Assignment).</summary>
public static class DdaRules
{
    /// <summary>Microsoft's DDA guidance for GPUs: 3 GB of low MMIO space.</summary>
    public const ulong LowMmioBytes = 3 * ProvenRules.GiB;

    /// <summary>How each host GPU is used now.</summary>
    public static GpuMode ModeOf(DisplayAdapter adapter, IEnumerable<VmInfo> vms)
    {
        if (adapter.IsDismounted || adapter.AssignedVmId is not null) return GpuMode.Dedicated;
        return vms.Any(v => v.Gpu is not null && PnpOf(v.Gpu.InstancePath) == adapter.PnpId.ToUpperInvariant())
            ? GpuMode.Partitioned
            : GpuMode.HostOnly;
    }

    private static string PnpOf(string instancePath) => PnpIdConverter.FromInstancePath(instancePath);

    /// <summary>What blocks dedicating <paramref name="adapter"/> to <paramref name="vm"/> (Hard) and what to know first (Soft).</summary>
    public static IReadOnlyList<ValidationMessage> CheckAttach(DisplayAdapter adapter, VmInfo vm, HostInfo host, IReadOnlyList<VmInfo> vms)
    {
        var list = new List<ValidationMessage>();
        void Hard(string m) => list.Add(new(Fields.Gpu, Severity.Hard, m));
        void Soft(string m) => list.Add(new(Fields.Gpu, Severity.Soft, m));

        if (!host.SupportsDedicatedGpus)
            Hard("Dedicating a GPU to a virtual machine (Discrete Device Assignment) needs Windows Server.");
        if (vm.Generation != ProvenRules.RequiredGeneration)
            Hard($"{vm.Name} must be a Generation 2 virtual machine.");
        if (vm.Dedicated is not null)
            Hard($"{vm.Name} already has {vm.Dedicated.FriendlyName}. Return it to the host first.");
        if (vm.Gpu is not null)
            Hard($"{vm.Name} has a partitioned GPU. Remove it first.");
        if (adapter.AssignedVmId is { } other && other != vm.Id)
            Hard($"{adapter.FriendlyName} is dedicated to {adapter.AssignedVmName}. Return it to the host first.");
        var sharing = vms.Where(v => v.Gpu is not null && PnpOf(v.Gpu.InstancePath) == adapter.PnpId.ToUpperInvariant()).Select(v => v.Name).ToList();
        if (sharing.Count > 0)
            Hard($"{adapter.FriendlyName} is partitioned to {string.Join(", ", sharing)}. Remove those partitions first.");
        if (string.IsNullOrEmpty(adapter.LocationPath))
            Hard($"Windows doesn't report a PCIe location path for {adapter.FriendlyName}, so it can't be dedicated.");

        var otherDisplays = host.Adapters.Count(a => !a.IsDismounted && a.PnpId != adapter.PnpId);
        if (otherDisplays == 0)
            Soft($"{adapter.FriendlyName} is the host's only display adapter. The host loses its display until the GPU is returned.");
        if (adapter.Vendor == GpuVendor.Amd)
            Soft("Some Radeon RX 6000 and 7000 cards don't reset when the virtual machine stops, and only come back after the host restarts.");
        return list;
    }
}
