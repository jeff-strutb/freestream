using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

/// <summary>Adds, updates and removes partition adapters with R9/R10 values.</summary>
public sealed class GpuPartitionService(PowerShellRunner runner)
{
    public static GpuResourceLimits ValuesFor(PartitionableGpu gpu, int percent) => GpuAllocation.Compute(gpu.Limits, percent);

    /// <summary>
    /// Adds the adapter by instance path (R7) if needed, removing an adapter on a different GPU, then sets
    /// Max* = Optimal* = round(host Max* x p / 100), Min* = host Min* (R10). VM must be Off (R3).
    /// </summary>
    public Task ApplyAsync(Guid vmId, PartitionableGpu gpu, int percent,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        if (!GpuAllocation.IsValidPercent(percent))
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Allocation must be 5-100% in steps of 5.");
        return runner.RunRawAsync(ScriptNames.SetGpuPartition, new
        {
            vmId = vmId.ToString(),
            instancePath = gpu.InstancePath,
            limits = Mapping.ToArgs(ValuesFor(gpu, percent)),
        }, ScriptAccess.Write, progress, ct);
    }

    public Task RemoveAsync(Guid vmId, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default) =>
        runner.RunRawAsync(ScriptNames.RemoveGpuPartition, new { vmId = vmId.ToString() }, ScriptAccess.Write, progress, ct);
}
