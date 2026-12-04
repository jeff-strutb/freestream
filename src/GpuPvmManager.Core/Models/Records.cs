using GpuPvmManager.Core.Drivers;

namespace GpuPvmManager.Core.Models;

/// <summary>Live host state. Hyper-V is the source of truth; this is rebuilt on every page load.</summary>
public sealed record HostInfo(
    string ComputerName, string OsCaption, int Build, bool IsServerSku,
    int LogicalProcessors, ulong TotalMemoryBytes, ulong FreeMemoryBytes,
    bool PolicyCompliant, bool PolicyManagedByGpo,
    IReadOnlyList<PartitionableGpu> Gpus, IReadOnlyList<VmSwitchInfo> Switches)
{
    public bool IsDomainJoined { get; init; }

    /// <summary>Present display-class devices on the host (for the "only display adapter" warning).</summary>
    public int DisplayAdapterCount { get; init; }

    /// <summary>Get-VMHost VirtualMachinePath.</summary>
    public string DefaultVmPath { get; init; } = "";

    /// <summary>Get-VMHost VirtualHardDiskPath.</summary>
    public string DefaultVhdPath { get; init; } = "";

    /// <summary>Raw R1 values (null = not set).</summary>
    public int? RequireSecureDeviceAssignment { get; init; }
    public int? RequireSupportedDeviceAssignment { get; init; }

    /// <summary>Every display adapter, including GPUs dismounted for DDA.</summary>
    public IReadOnlyList<DisplayAdapter> Adapters { get; init; } = [];

    /// <summary>Confirm-SecureBootUEFI; null when it can't be read (legacy BIOS).</summary>
    public bool? SecureBootOn { get; init; }

    /// <summary>Test signing in effect in this boot (bcdedit testsigning Yes and the current boot honours it).</summary>
    public bool TestSigningOn { get; init; }

    /// <summary>DDA is Windows Server only.</summary>
    public bool SupportsDedicatedGpus => IsServerSku;

    public DisplayAdapter? FindAdapter(string? pnpOrLocation) =>
        pnpOrLocation is null ? null
        : Adapters.FirstOrDefault(a => string.Equals(a.PnpId, pnpOrLocation, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(a.LocationPath, pnpOrLocation, StringComparison.OrdinalIgnoreCase));

    public PartitionableGpu? FindGpu(string? instancePath) =>
        instancePath is null ? null
        : Gpus.FirstOrDefault(g => string.Equals(g.InstancePath, instancePath, StringComparison.OrdinalIgnoreCase));
}

public sealed record PartitionableGpu(
    string InstancePath, string PnpId, string FriendlyName,
    ulong VramBytes, string DriverVersion, DateOnly DriverDate, string InfName,
    IReadOnlyList<int> ValidPartitionCounts, int PartitionCount,
    GpuResourceLimits Limits, double CommittedPercent)
{
    /// <summary>DriverStore\FileRepository folder of the installed driver package (R11).</summary>
    public string DriverPackageFolder { get; init; } = "";
}

/// <summary>
/// Normalized partition resource values (R9): 1,000,000,000 = 100% for VRAM, Decode and Compute;
/// UInt64.MaxValue = 100% for Encode.
/// </summary>
public sealed record GpuResourceLimits(
    ulong MinVram, ulong MaxVram, ulong OptimalVram,
    ulong MinEncode, ulong MaxEncode, ulong OptimalEncode,
    ulong MinDecode, ulong MaxDecode, ulong OptimalDecode,
    ulong MinCompute, ulong MaxCompute, ulong OptimalCompute);

public sealed record VmSwitchInfo(Guid Id, string Name, string SwitchType);

public sealed record VmInfo(
    Guid Id, string Name, VmState State, int Generation, string Version,
    int ProcessorCount, ulong StartupMemoryBytes, bool DynamicMemory,
    ulong LowMmioBytes, ulong HighMmioBytes, bool GuestControlledCacheTypes,
    string AutomaticStopAction, string CheckpointType,
    GpuAssignment? Gpu, DriverSyncStatus DriverStatus,
    IReadOnlyList<ComplianceIssue> Issues)
{
    public ulong AssignedMemoryBytes { get; init; }
    public string? DiskPath { get; init; }
    public string ConfigurationPath { get; init; } = "";
    public bool SecureBootEnabled { get; init; }
    public bool TpmEnabled { get; init; }
    public bool GuestServiceInterfaceEnabled { get; init; }

    /// <summary>Hyper-V integration services and whether each is enabled (R13).</summary>
    public IReadOnlyList<IntegrationServiceState> IntegrationServices { get; init; } = [];
    public DriverManifest? Manifest { get; init; }

    /// <summary>GPU dedicated to this VM with DDA, if any.</summary>
    public DedicatedGpu? Dedicated { get; init; }

    /// <summary>Firmware Secure Boot template (MicrosoftWindows or MicrosoftUEFICertificateAuthority).</summary>
    public string SecureBootTemplate { get; init; } = "";

    /// <summary>Windows or Linux: chosen at creation or on the VM's page, else inferred from the Secure Boot template.</summary>
    public GuestOs GuestOs { get; init; } = GuestOs.Unknown;

    public bool IsOff => State == VmState.Off;
    public bool IsRunning => State == VmState.Running;
}

/// <param name="Key">Stable id: the service GUID from Get-VMIntegrationService's Id (not the localized name).</param>
public sealed record IntegrationServiceState(string Key, string Name, bool Enabled);

public sealed record GpuAssignment(string InstancePath, int AllocationPercent, GpuResourceLimits Values);

/// <summary>Hyper-V VM states. A Saved VM is not Off (R3).</summary>
public enum VmState
{
    Other,
    Off,
    Running,
    Saved,
    Paused,
    Starting,
    Stopping,
    Saving,
    Pausing,
    Resuming,
    Reset,
}

public static class VmStateParser
{
    public static VmState Parse(string? value) =>
        Enum.TryParse<VmState>(value, ignoreCase: true, out var s) ? s : VmState.Other;
}

public enum DriverSyncStatus
{
    /// <summary>VM has no GPU partition adapter.</summary>
    NotApplicable,
    UpToDate,
    HostDriverUpdated,
    DifferentGpu,
    NeverSynced,
    WaitingForWindowsInstallation,
    CantRead,
    /// <summary>Windows guest on an AMD GPU whose copy has no OpenGL driver (atio6axx.dll).</summary>
    NoOpenGl,
}

public enum ComplianceIssueKind
{
    NotGeneration2,
    DynamicMemory,
    GuestControlledCacheTypes,
    LowMmio,
    HighMmio,
    AutomaticStopAction,
    CheckpointType,
    IntegrationServices,
    GpuMissingOnHost,
    GpuAllocationUnset,
    DevicePolicy,
    DevicePolicyGpo,
    DriverSync,
    DedicatedSettings,
    GuestOsUnknown,
}

/// <param name="Fixable">True when the app can fix it in one action (subject to the VM being Off).</param>
public sealed record ComplianceIssue(ComplianceIssueKind Kind, string Title, string Detail, bool Fixable);
