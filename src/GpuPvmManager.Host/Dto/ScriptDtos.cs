namespace GpuPvmManager.Host.Dto;

/// <summary>A running install, as Hyper-V sees it. DiskBytes is a string, like every ulong from a script.</summary>
public sealed record InstallStatusDto(string State, string DiskBytes, int CpuUsage);

// Shapes of the JSON each script returns in "data". ulong values arrive as decimal strings.

public sealed record PrerequisitesDto(
    bool IsServerSku, string OsCaption, int Build, bool HyperVInstalled, string HyperVInstallHint,
    bool VmmsRunning, bool VmmsExists, bool ModuleImports, string? ModuleError, string PsVersion);

public sealed record LimitsDto(
    ulong MinVram, ulong MaxVram, ulong OptimalVram,
    ulong MinEncode, ulong MaxEncode, ulong OptimalEncode,
    ulong MinDecode, ulong MaxDecode, ulong OptimalDecode,
    ulong MinCompute, ulong MaxCompute, ulong OptimalCompute);

public sealed record GpuDto(
    string InstancePath, string PnpId, string FriendlyName, ulong VramBytes,
    string? DriverVersion, string? DriverDate, string? InfName, string? DriverPackageFolder,
    int[] ValidPartitionCounts, int PartitionCount, LimitsDto Limits);

public sealed record SwitchDto(string Id, string Name, string SwitchType);

public sealed record HostInventoryDto(
    string ComputerName, string OsCaption, int Build, bool IsServerSku, bool IsDomainJoined,
    int LogicalProcessors, ulong TotalMemoryBytes, ulong FreeMemoryBytes, int DisplayAdapterCount,
    string DefaultVmPath, string DefaultVhdPath,
    int? RequireSecureDeviceAssignment, int? RequireSupportedDeviceAssignment,
    GpuDto[] Gpus, SwitchDto[] Switches, AdapterDto[]? Adapters, bool? SecureBoot, bool TestSigning);

public sealed record AdapterDto(
    string PnpId, string? LocationPath, string? FriendlyName, string? DriverVersion, string? Status,
    bool IsPartitionable, bool IsDismounted, string? AssignedVmId, string? AssignedVmName,
    string? VendorSoftwareVersion, ulong VramBytes);

public sealed record GpuAdapterDto(string Id, string InstancePath, LimitsDto Limits);

public sealed record VmDto(
    string Id, string Name, string State, int Generation, string Version,
    int ProcessorCount, ulong MemoryStartupBytes, ulong MemoryAssignedBytes, bool DynamicMemory,
    ulong LowMmioBytes, ulong HighMmioBytes, bool GuestControlledCacheTypes,
    string AutomaticStopAction, string CheckpointType, string Path, string? DiskPath,
    bool SecureBoot, bool TpmEnabled, bool GuestServiceInterface, IntegrationServiceDto[]? IntegrationServices, GpuAdapterDto[] GpuAdapters,
    string? SecureBootTemplate, DedicatedDeviceDto[]? DedicatedDevices);

public sealed record DedicatedDeviceDto(string LocationPath, string InstanceId, string? Name);

public sealed record IntegrationServiceDto(string Key, string Name, bool Enabled);

public sealed record VmInventoryDto(VmDto[] Vms);

public sealed record PolicyDto(int? RequireSecureDeviceAssignment, int? RequireSupportedDeviceAssignment, bool Compliant);

public sealed record GpoDto(bool IsDomainJoined, bool ManagedByGpo, string? Detail);

public sealed record NewVmDto(string VmId, string? ConfigPath);

public sealed record DeployDto(string VhdxPath, bool Deployed, string? ImageFile);

public sealed record EditionDto(int Index, string Name, string Description, ulong SizeBytes, string[] Languages, int Architecture);

public sealed record EditionsDto(string ImageFile, EditionDto[] Editions);

public sealed record RepoFolderDto(string Name, string HostPath);

public sealed record DriverFilesDto(
    string PnpId, string DriverVersion, string? DriverDate, string InfName,
    RepoFolderDto[] RepoFolders, string[] LooseFiles, string[] Skipped,
    RepoFolderDto[]? ComponentFolders = null, string[]? OpenGlFolders = null);

public sealed record OfflineSyncDto(int CopiedRepoFolders, int CopiedLooseFiles, int Removed, bool Verified);

public sealed record ReadManifestDto(bool WindowsFound, string? ManifestJson, string[]? GuestRepoFolders);

public sealed record RemoveDriversDto(int Removed);

public sealed record DirectSyncDto(int CopiedRepoFolders, int CopiedLooseFiles, int PendingReboot, bool RestartRequired);

public sealed record GuestDeviceDto(string FriendlyName, string InstanceId, string Status, int ProblemCode, string DriverVersion);

/// <param name="GuestDriverVersion">The host driver last copied into the guest, from its manifest; empty if there isn't one.</param>
/// <param name="D3d">What dxdiag says of the GPU: hardware, none, or unknown when it gave no answer the app can read.</param>
public sealed record VerifyDto(GuestDeviceDto[] Devices, string GuestDriverVersion, string D3d);

public sealed record GuestSetupDto(string ImageState);

public sealed record EventDto(string LogName, int Id, int Level, DateTimeOffset TimeCreated, string Message);

public sealed record EventsDto(EventDto[] Events);

public sealed record DiagnosticsDto(string ZipPath, ulong SizeBytes);

public sealed record PowerStateDto(bool Completed, string? Reason, string State);

public sealed record RemovedDto(string[] Removed);

public sealed record DismountResultDto(string Path, string State);

public sealed record DismountDto(DismountResultDto[] Results);

public sealed record DdaDto(bool Attached, bool Detached, string? LocationPath, string? FriendlyName);

public sealed record ExtractDto(
    string DisplayInf, string? AudioInf, string[] ComponentInfs, string[] RestrictedInfs, bool DisplayHasOpenGl, string DriverVersion);

public sealed record PatchDto(string[] Patched);

public sealed record TestModeDto(bool TestSigningConfigured);

public sealed record HostSigningStatusDto(bool? SecureBoot, bool TestSigningConfigured, bool TestSigningEffective, bool BitLockerOn);

public sealed record HostInstallDto(string Status, string FriendlyName, string DriverVersion);

public sealed record FinishDto(bool? SecureBoot, bool TestSigningEffective, bool MediaFoundationInstalled);

public sealed record GuestInstallDto(bool RebootRequired, GuestDeviceDto[] Devices);

public sealed record WslLibrariesDto(Dictionary<string, string> Libraries);
