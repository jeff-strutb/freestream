using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;

namespace GpuPvmManager.Core.Validation;

public enum Severity
{
    /// <summary>Blocks Create and Apply.</summary>
    Hard,
    /// <summary>Warning; the change is still allowed.</summary>
    Soft,
}

public static class Fields
{
    public const string Processors = "Processors";
    public const string Memory = "Memory";
    public const string Vhdx = "Vhdx";
    public const string Gpu = "Gpu";
    public const string Allocation = "Allocation";
}

public sealed record ValidationMessage(string Field, Severity Severity, string Message);

/// <param name="NewVhdxBytes">Size of a new VHDX to create, or null when using an existing disk.</param>
/// <param name="GpuInstancePath">Selected GPU, or null for None.</param>
public sealed record ResourceRequest(
    int ProcessorCount,
    ulong StartupMemoryBytes,
    ulong? NewVhdxBytes,
    string? GpuInstancePath,
    int GpuPercent);

/// <param name="TargetVolumeFreeBytes">Free space on the VHDX target volume, if known.</param>
public sealed record HostSnapshot(
    HostInfo Host,
    IReadOnlyList<VmInfo> Vms,
    ulong HostReserveBytes,
    ulong? TargetVolumeFreeBytes = null);

/// <summary>Host resource rules. Every limit comes from live host data.</summary>
public static class ResourceValidator
{
    /// <param name="thisVmId">The VM being modified (excluded from "other VM" sums), or null when creating.</param>
    public static IReadOnlyList<ValidationMessage> Validate(ResourceRequest r, HostSnapshot s, Guid? thisVmId = null)
    {
        var list = new List<ValidationMessage>();
        var host = s.Host;
        var others = s.Vms.Where(v => thisVmId is null || v.Id != thisVmId.Value).ToList();
        var thisVm = thisVmId is null ? null : s.Vms.FirstOrDefault(v => v.Id == thisVmId.Value);

        // Virtual processors.
        var maxVp = host.LogicalProcessors;
        if (r.ProcessorCount < ProvenRules.MinProcessors || r.ProcessorCount > maxVp)
            list.Add(new(Fields.Processors, Severity.Hard,
                $"Virtual processors must be between {ProvenRules.MinProcessors} and {maxVp}."));
        else
        {
            var running = others.Where(v => v.IsRunning).Sum(v => v.ProcessorCount);
            if (running + r.ProcessorCount > maxVp)
                list.Add(new(Fields.Processors, Severity.Soft,
                    $"Running virtual machines plus this one use {running + r.ProcessorCount} virtual processors; the host has {maxVp} logical processors."));
        }

        // Startup memory.
        var maxMem = host.TotalMemoryBytes > s.HostReserveBytes ? host.TotalMemoryBytes - s.HostReserveBytes : 0;
        if (r.StartupMemoryBytes < ProvenRules.MinStartupMemoryBytes || r.StartupMemoryBytes > maxMem)
            list.Add(new(Fields.Memory, Severity.Hard,
                $"Startup memory must be between {Format.Bytes(ProvenRules.MinStartupMemoryBytes)} and {Format.Bytes(maxMem)}."));
        else if (r.StartupMemoryBytes % ProvenRules.GiB != 0)
            list.Add(new(Fields.Memory, Severity.Hard, "Startup memory must be a whole number of gigabytes."));
        else
        {
            // Memory this VM already holds is free for it to use again.
            var free = host.FreeMemoryBytes + (thisVm is { IsRunning: true } ? thisVm.AssignedMemoryBytes : 0);
            var freeAfterReserve = free > s.HostReserveBytes ? free - s.HostReserveBytes : 0;
            if (r.StartupMemoryBytes > freeAfterReserve)
                list.Add(new(Fields.Memory, Severity.Soft,
                    $"Only {Format.Bytes(freeAfterReserve)} is free after the host reserve."));

            var allStartup = others.Aggregate(0UL, (acc, v) => acc + v.StartupMemoryBytes) + r.StartupMemoryBytes;
            if (allStartup > maxMem)
                list.Add(new(Fields.Memory, Severity.Soft,
                    $"If every virtual machine runs at once, they need {Format.Bytes(allStartup)}; {Format.Bytes(maxMem)} is available after the host reserve."));
        }

        // VHDX.
        if (r.NewVhdxBytes is { } vhdx)
        {
            if (vhdx < ProvenRules.MinVhdxBytes)
                list.Add(new(Fields.Vhdx, Severity.Hard, $"The virtual hard disk must be at least {Format.Bytes(ProvenRules.MinVhdxBytes)}."));
            else if (s.TargetVolumeFreeBytes is { } freeDisk && vhdx > freeDisk)
                list.Add(new(Fields.Vhdx, Severity.Soft,
                    $"The disk can grow to {Format.Bytes(vhdx)}, but the volume has {Format.Bytes(freeDisk)} free."));
        }

        // GPU.
        if (r.GpuInstancePath is not null)
        {
            var gpu = host.FindGpu(r.GpuInstancePath);
            if (gpu is null)
                list.Add(new(Fields.Gpu, Severity.Hard, "Choose a GPU that the host reports as partitionable."));
            else
            {
                if (host.DisplayAdapterCount <= 1)
                    list.Add(new(Fields.Gpu, Severity.Soft,
                        $"{gpu.FriendlyName} is the host's only display adapter."));

                if (!GpuAllocation.IsValidPercent(r.GpuPercent))
                    list.Add(new(Fields.Allocation, Severity.Hard,
                        $"GPU allocation must be between {GpuAllocation.MinPercent}% and {GpuAllocation.MaxPercent}% in steps of {GpuAllocation.Step}%."));
                else
                {
                    var othersCommitted = CommittedByOthers(gpu, others);
                    if (othersCommitted + r.GpuPercent > 100.0 + 1e-9)
                        list.Add(new(Fields.Allocation, Severity.Soft,
                            $"{gpu.FriendlyName} would be {othersCommitted + r.GpuPercent:0}% committed across virtual machines."));
                }
            }
        }

        return list;
    }

    public static double CommittedByOthers(PartitionableGpu gpu, IEnumerable<VmInfo> others) =>
        GpuAllocation.CommittedPercent(
            others.Where(v => v.Gpu is not null &&
                              string.Equals(v.Gpu.InstancePath, gpu.InstancePath, StringComparison.OrdinalIgnoreCase))
                  .Select(v => v.Gpu!.Values.OptimalVram),
            gpu.Limits.MaxVram);

    public static bool HasHard(IEnumerable<ValidationMessage> messages) => messages.Any(m => m.Severity == Severity.Hard);
}
