namespace GpuPvmManager.Host.PowerShell;

/// <summary>Embedded script names (Scripts\&lt;name&gt;.ps1).</summary>
public static class ScriptNames
{
    public const string TestPrerequisites = "Test-Prerequisites";
    public const string GetHostInventory = "Get-HostInventory";
    public const string GetVmInventory = "Get-VmInventory";
    public const string SetDeviceAssignmentPolicy = "Set-DeviceAssignmentPolicy";
    public const string NewGpuVm = "New-GpuVm";
    public const string DeployWindowsImage = "Deploy-WindowsImage";
    public const string GetWindowsEditions = "Get-WindowsEditions";
    public const string SetVmResources = "Set-VmResources";
    public const string SetGpuPartition = "Set-GpuPartition";
    public const string RemoveGpuPartition = "Remove-GpuPartition";
    public const string GetGpuDriverFiles = "Get-GpuDriverFiles";
    public const string SyncGpuDriverOffline = "Sync-GpuDriver.Offline";
    public const string SyncGpuDriverDirect = "Sync-GpuDriver.Direct";
    public const string GetHyperVEvents = "Get-HyperVEvents";
    public const string ExportDiagnostics = "Export-Diagnostics";
    public const string SetVmPowerState = "Set-VmPowerState";
    public const string RemoveVmArtifacts = "Remove-VmArtifacts";
    public const string DismountImage = "Dismount-Image";
    public const string SetDdaAssignment = "Set-DdaAssignment";
    public const string InstallHostDriver = "Install-HostDriver";
    public const string InstallGuestDriverDirect = "Install-GuestDriver.Direct";
    public const string GetWslLibraries = "Get-WslLibraries";
    public const string SetVmInstallMedia = "Set-VmInstallMedia";

    public static IReadOnlyList<string> All { get; } =
    [
        TestPrerequisites, GetHostInventory, GetVmInventory, SetDeviceAssignmentPolicy, NewGpuVm,
        DeployWindowsImage, GetWindowsEditions, SetVmResources, SetGpuPartition, RemoveGpuPartition,
        GetGpuDriverFiles, SyncGpuDriverOffline, SyncGpuDriverDirect, GetHyperVEvents, ExportDiagnostics,
        SetVmPowerState, RemoveVmArtifacts, DismountImage, SetDdaAssignment, InstallHostDriver,
        InstallGuestDriverDirect, GetWslLibraries, SetVmInstallMedia,
    ];
}
