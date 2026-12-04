using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.Services;

/// <summary>
/// Fixed sample host and virtual machines for <c>--demo</c>, used for screenshots. Nothing is read from or run on the
/// host in that mode: the script runner refuses every script, and data goes to a temporary folder.
/// </summary>
public static class DemoData
{
    public const string Argument = "--demo";
    public const string HostName = "HV-STUDIO";

    private const string GpuPath = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3B1002&REV_C8\6&1A2B3C4D&0&00000019";
    private static readonly ulong Vram = 24 * ProvenRules.GiB;

    private static readonly GpuResourceLimits Full = new(
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull,
        0, ProvenRules.NormalizedFullEncode, ProvenRules.NormalizedFullEncode,
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull,
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull);

    public static InventorySnapshot Snapshot()
    {
        var gpu = new PartitionableGpu(GpuPath, GpuPath, "AMD Radeon RX 7900 XTX", Vram,
            "32.0.32015.2008", new DateOnly(2026, 11, 18), "oem14.inf", [1, 2, 4, 8, 16, 32], 32, Full, 0)
        {
            DriverPackageFolder = "u0412872.inf_amd64_3f2c8d1e6b0a4c57",
        };
        var host = new HostInfo(HostName, "Microsoft Windows Server 2025 Datacenter", 26100, true,
            32, 128 * ProvenRules.GiB, 61 * ProvenRules.GiB, true, false, [gpu],
            [new VmSwitchInfo(Guid.Parse("6f1c2a3b-0d4e-4f5a-9b6c-7d8e9f0a1b2c"), "External", "External")])
        {
            DisplayAdapterCount = 2,
        };

        VmInfo[] vms =
        [
            Vm("Studio-Win11", VmState.Running, 8, 16, 50, DriverSyncStatus.UpToDate, GuestOs.Windows),
            Vm("Render-Ubuntu", VmState.Running, 12, 32, 25, DriverSyncStatus.UpToDate, GuestOs.Linux),
            Vm("Edit-Bay-02", VmState.Off, 8, 16, 25, DriverSyncStatus.HostDriverUpdated, GuestOs.Windows),
            Vm("Lab-Debian", VmState.Off, 4, 8, null, DriverSyncStatus.NotApplicable, GuestOs.Linux),
        ];
        // The same rules the live inventory applies, so each row's warnings are the app's own.
        var list = vms.Select(v => v with { Issues = ComplianceChecker.Check(v, host) }).ToList();
        return new InventorySnapshot(HostInventoryService.WithCommitted(host, list), list, DateTimeOffset.UtcNow);
    }

    /// <param name="percent">GPU allocation; 0 is an adapter with no values set, null no adapter.</param>
    private static VmInfo Vm(string name, VmState state, int cpus, int memoryGiB, int? percent, DriverSyncStatus driver, GuestOs os)
    {
        GpuAssignment? gpu = percent switch
        {
            null => null,
            0 => new GpuAssignment(GpuPath, 0, new GpuResourceLimits(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)),
            { } p => new GpuAssignment(GpuPath, p, GpuAllocation.Compute(Full, p)),
        };
        var services = ProvenRules.DisabledIntegrationServices.Select(s => new IntegrationServiceState(s.Key, s.Name, false))
            .Concat(ProvenRules.KeptIntegrationServices.Select(s => new IntegrationServiceState(s.Key, s.Name, true)))
            .ToList();
        // A stable id per name, so the same VM keeps its id across refreshes.
        var id = new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
        return new VmInfo(id, name, state, ProvenRules.RequiredGeneration, "12.0",
            cpus, (ulong)memoryGiB * ProvenRules.GiB, ProvenRules.DynamicMemory,
            ProvenRules.LowMmioBytes, MmioSizing.HighMmioBytes(Vram), ProvenRules.GuestControlledCacheTypes,
            ProvenRules.AutomaticStopAction, ProvenRules.CheckpointType, gpu, driver, [])
        {
            AssignedMemoryBytes = state == VmState.Running ? (ulong)memoryGiB * ProvenRules.GiB : 0,
            IntegrationServices = services,
            GuestOs = os,
            SecureBootEnabled = os == GuestOs.Windows,
            TpmEnabled = os == GuestOs.Windows,
        };
    }
}
