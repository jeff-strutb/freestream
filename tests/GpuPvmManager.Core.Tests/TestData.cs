using System.Text.Json;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Events;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;

namespace GpuPvmManager.Core.Tests;

internal static class TestData
{
    public const ulong GiB = ProvenRules.GiB;

    public const string AmdInstancePath =
        @"\\?\PCI#VEN_1002&DEV_744C&SUBSYS_471E1DA2&REV_C8#6&3a2260d7&0&00000008#{064092b3-625e-43bf-9eb5-dc845897dd59}\GPUPARAV";
    public const string AmdPnpId = @"PCI\VEN_1002&DEV_744C&SUBSYS_471E1DA2&REV_C8\6&3A2260D7&0&00000008";

    public const string IntelInstancePath =
        @"\\?\PCI#VEN_8086&DEV_A780&SUBSYS_7D251462&REV_04#3&11583659&0&10#{064092b3-625e-43bf-9eb5-dc845897dd59}\GPUPARAV";

    public static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>Host Max* per R9: 1e9 for VRAM/Decode/Compute, UInt64.MaxValue for Encode; Min* 0 (proven card).</summary>
    public static GpuResourceLimits HostLimits { get; } = new(
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull,
        0, ProvenRules.NormalizedFullEncode, ProvenRules.NormalizedFullEncode,
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull,
        0, ProvenRules.NormalizedFull, ProvenRules.NormalizedFull);

    public static PartitionableGpu Amd7900Xtx(double committed = 0) => new(
        AmdInstancePath, AmdPnpId, "AMD Radeon RX 7900 XTX",
        24 * GiB, "32.0.21025.1001", new DateOnly(2026, 9, 30), "oem12.inf",
        [32], 32, HostLimits, committed)
    { DriverPackageFolder = "u0412345.inf_amd64_0123456789abcdef" };

    public static PartitionableGpu IntelUhd770() => new(
        IntelInstancePath, PnpIdConverter.FromInstancePath(IntelInstancePath), "Intel(R) UHD Graphics 770",
        0, "32.0.101.6874", new DateOnly(2026, 6, 1), "oem40.inf",
        [32], 32, HostLimits, 0);

    public static HostInfo Host(
        int logical = 32, ulong totalGb = 128, ulong freeGb = 96,
        bool server = true, bool policyCompliant = true, int displayAdapters = 2,
        IReadOnlyList<PartitionableGpu>? gpus = null) =>
        new("STRUTB-S3", "Microsoft Windows Server 2025 Datacenter", 26100, server,
            logical, totalGb * GiB, freeGb * GiB, policyCompliant, false,
            gpus ?? [Amd7900Xtx(), IntelUhd770()], [])
        { DisplayAdapterCount = displayAdapters };

    /// <summary>R13-compliant integration services: the four disabled, Shutdown and Heartbeat on.</summary>
    public static IReadOnlyList<IntegrationServiceState> R13Services(params string[] alsoEnabled) =>
        ProvenRules.DisabledIntegrationServices
            .Select(s => new IntegrationServiceState(s.Key, s.Name, alsoEnabled.Contains(s.Name)))
            .Concat(ProvenRules.KeptIntegrationServices.Select(s => new IntegrationServiceState(s.Key, s.Name, true)))
            .ToList();

    /// <summary>A VM configured exactly as the original scripts configured JulianPC, plus R13.</summary>
    public static VmInfo JulianPc(
        int percent = 100, VmState state = VmState.Off, int processors = 8, ulong startupGb = 16,
        DriverSyncStatus driver = DriverSyncStatus.UpToDate, Guid? id = null) =>
        new(id ?? Guid.Parse("5b0e0c4e-7c61-4e0b-9e0a-1e2b3c4d5e6f"), "JulianPC", state, 2, "12.0",
            processors, startupGb * GiB, false,
            1 * GiB, 64 * GiB, true, "TurnOff", "Disabled",
            new GpuAssignment(AmdInstancePath, percent, GpuAllocation.Compute(HostLimits, percent)),
            driver, [])
        { AssignedMemoryBytes = state == VmState.Running ? startupGb * GiB : 0, IntegrationServices = R13Services() };

    public static VmInfo PlainVm(string name, VmState state, int processors, ulong startupGb) =>
        new(Guid.NewGuid(), name, state, 2, "12.0", processors, startupGb * GiB, false,
            128UL << 20, 512 * GiB, false, "Save", "Production", null, DriverSyncStatus.NotApplicable, [])
        { AssignedMemoryBytes = state == VmState.Running ? startupGb * GiB : 0 };

    public static IReadOnlyList<HyperVEvent> JulianPcEvents()
    {
        var json = File.ReadAllText(FixturePath("julianpc-events.json"));
        return JsonSerializer.Deserialize<List<HyperVEvent>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    public static DriverManifest ManifestFor(PartitionableGpu gpu) => new()
    {
        GpuPnpId = gpu.PnpId,
        FriendlyName = gpu.FriendlyName,
        DriverVersion = gpu.DriverVersion,
        DriverDate = gpu.DriverDate.ToString("yyyy-MM-dd"),
        InfName = gpu.InfName,
        RepoFolders = [gpu.DriverPackageFolder],
        LooseFiles = [@"C:\Windows\System32\amdxc64.dll"],
        OpenGlFolders = PciIds.Vendor(gpu.PnpId) == GpuVendor.Amd ? ["amdogl.inf_amd64_7e1bcb0bd522269a"] : [],
        SyncedUtc = DateTimeOffset.Parse("2026-11-04T18:30:00Z"),
        Method = ManifestMethods.Offline,
        AppVersion = "1.0.0",
    };
}
