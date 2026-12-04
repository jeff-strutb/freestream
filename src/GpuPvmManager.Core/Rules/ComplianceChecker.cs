using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Core.Rules;

/// <summary>
/// Checks a VM against the proven rules. R5/R6 are only required of VMs with a GPU partition adapter;
/// a VM without one is only checked for Generation 2.
/// </summary>
public static class ComplianceChecker
{
    public static IReadOnlyList<ComplianceIssue> Check(VmInfo vm, HostInfo host)
    {
        var issues = new List<ComplianceIssue>();

        if (vm.Generation != ProvenRules.RequiredGeneration)
            issues.Add(new(ComplianceIssueKind.NotGeneration2,
                "Not a Generation 2 virtual machine",
                $"GPU partitioning requires Generation 2. {vm.Name} is Generation {vm.Generation}, which can't be changed in place.",
                Fixable: false));

        if (vm.Gpu is null && vm.Dedicated is null) return issues;
        var dedicated = vm.Dedicated is not null;
        var what = dedicated ? "A dedicated GPU" : "GPU partitioning";

        if (vm.DynamicMemory)
            issues.Add(new(ComplianceIssueKind.DynamicMemory, "Dynamic memory is on",
                $"{what} requires dynamic memory to be off.", true));

        if (vm.GuestControlledCacheTypes != ProvenRules.GuestControlledCacheTypes)
            issues.Add(new(ComplianceIssueKind.GuestControlledCacheTypes, "Guest-controlled cache types are off",
                "GuestControlledCacheTypes must be on.", true));

        var requiredLow = dedicated ? DdaRules.LowMmioBytes : ProvenRules.LowMmioBytes;
        if (dedicated ? vm.LowMmioBytes < requiredLow : vm.LowMmioBytes != requiredLow)
            issues.Add(new(ComplianceIssueKind.LowMmio, $"Low MMIO space isn't {Format.Bytes(requiredLow)}",
                $"LowMemoryMappedIoSpace is {Format.Bytes(vm.LowMmioBytes)}; it must be {(dedicated ? "at least " : "")}{Format.Bytes(requiredLow)}.", true));

        if (vm.Dedicated is { } d)
        {
            var adapter = host.FindAdapter(d.LocationPath);
            var required = MmioSizing.HighMmioBytes(adapter?.VramBytes ?? 0);
            if (vm.HighMmioBytes < required)
                issues.Add(new(ComplianceIssueKind.HighMmio, "High MMIO space is too small",
                    $"HighMemoryMappedIoSpace is {Format.Bytes(vm.HighMmioBytes)}; {d.FriendlyName} needs at least {Format.Bytes(required)}.", true));
        }

        if (vm.Gpu is not null)
        {
            var gpu = host.FindGpu(vm.Gpu.InstancePath);
            if (gpu is null)
            {
                issues.Add(new(ComplianceIssueKind.GpuMissingOnHost, "Assigned GPU isn't on this host",
                    "The partition adapter's instance path no longer exists on the host, which happens after a GPU swap. Choose a GPU under Graphics.",
                    Fixable: false));
            }
            else
            {
                var required = MmioSizing.HighMmioBytes(gpu.VramBytes);
                if (vm.HighMmioBytes < required)
                    issues.Add(new(ComplianceIssueKind.HighMmio, "High MMIO space is too small",
                        $"HighMemoryMappedIoSpace is {Format.Bytes(vm.HighMmioBytes)}; {gpu.FriendlyName} with {Format.Bytes(gpu.VramBytes)} of VRAM needs at least {Format.Bytes(required)}.",
                        true));
            }

            if (vm.Gpu.Values.OptimalVram == 0)
                issues.Add(new(ComplianceIssueKind.GpuAllocationUnset, "GPU allocation isn't set",
                    "The partition adapter has no resource values. Apply an allocation under Graphics.", gpu is not null));
        }

        if (!string.Equals(vm.AutomaticStopAction, ProvenRules.AutomaticStopAction, StringComparison.OrdinalIgnoreCase))
            issues.Add(new(ComplianceIssueKind.AutomaticStopAction, "Automatic stop action isn't Turn off",
                $"AutomaticStopAction is {vm.AutomaticStopAction}; it must be TurnOff.", true));

        if (!string.Equals(vm.CheckpointType, ProvenRules.CheckpointType, StringComparison.OrdinalIgnoreCase))
            issues.Add(new(ComplianceIssueKind.CheckpointType, "Checkpoints are on",
                $"CheckpointType is {vm.CheckpointType}; it must be Disabled.", true));

        var unwanted = vm.IntegrationServices.Where(s => s.Enabled && ProvenRules.IsDisabledIntegrationService(s.Key)).ToList();
        if (unwanted.Count > 0)
            issues.Add(new(ComplianceIssueKind.IntegrationServices, "Integration services are on",
                $"{string.Join(", ", unwanted.Select(s => s.Name))} must be off. Shutdown and Heartbeat may stay on.", true));

        if (host.IsServerSku && !host.PolicyCompliant)
            issues.Add(new(ComplianceIssueKind.DevicePolicy, $"Windows Server blocks {(dedicated ? "device assignment" : "GPU partitioning")}",
                "RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment must be 0, or the virtual machine fails to start with \"Insufficient system resources\" (VMMS event 34508).",
                true));

        if (host.IsServerSku && host.PolicyManagedByGpo)
            issues.Add(new(ComplianceIssueKind.DevicePolicyGpo, "A domain Group Policy manages the device-assignment policy",
                "The next policy refresh can revert the fix. Ask a domain administrator to set both values to 0 in the GPO.",
                false));

        var linuxNotSetUp = vm.GuestOs == GuestOs.Linux && vm.DriverStatus is DriverSyncStatus.CantRead or DriverSyncStatus.NeverSynced;
        switch (vm.DriverStatus)
        {
            case DriverSyncStatus.CantRead or DriverSyncStatus.NeverSynced when linuxNotSetUp:
                issues.Add(new(ComplianceIssueKind.DriverSync, "The GPU isn't set up in Linux yet",
                    "Select Fix to set it up. The app connects over SSH, installs what the GPU needs and copies the host's driver. It shows each step and takes several minutes.", true));
                break;
            case DriverSyncStatus.CantRead:
                issues.Add(new(ComplianceIssueKind.DriverSync, "GPU driver hasn't been checked",
                    "The app has no record of this guest's driver and can only read its disk while it's off. Shut it down and open this page again to check, or select Fix to copy the host's driver now.", true));
                break;
            case DriverSyncStatus.HostDriverUpdated:
            case DriverSyncStatus.DifferentGpu:
            case DriverSyncStatus.NeverSynced:
                issues.Add(new(ComplianceIssueKind.DriverSync, $"Drivers: {DriverSyncEvaluator.Describe(vm.DriverStatus)}",
                    "The guest's GPU driver must match the host driver.", true));
                break;
            case DriverSyncStatus.NoOpenGl:
                issues.Add(new(ComplianceIssueKind.DriverSync, "Drivers: No OpenGL driver",
                    "The guest has the host's display driver but not AMD's OpenGL driver, so OpenGL programs fail with \"LoadLibrary failed with error 126\". Select Fix to copy it.", true));
                break;
            case DriverSyncStatus.WaitingForWindowsInstallation:
                issues.Add(new(ComplianceIssueKind.DriverSync, "Drivers: Waiting for Windows installation",
                    "Install Windows, shut down the virtual machine, then select Copy drivers.", false));
                break;
        }

        return issues;
    }

    /// <summary>Issues fixed by applying R5/R6 settings in one action (VM must be Off).</summary>
    public static bool IsSettingsIssue(ComplianceIssueKind k) => k is
        ComplianceIssueKind.DynamicMemory or ComplianceIssueKind.GuestControlledCacheTypes or
        ComplianceIssueKind.LowMmio or ComplianceIssueKind.HighMmio or
        ComplianceIssueKind.AutomaticStopAction or ComplianceIssueKind.CheckpointType or
        ComplianceIssueKind.IntegrationServices;
}

public static class Format
{
    public static string Bytes(ulong bytes)
    {
        const double gib = ProvenRules.GiB;
        if (bytes >= ProvenRules.GiB)
        {
            var v = bytes / gib;
            return v == Math.Floor(v) ? $"{v:0} GB" : $"{v:0.#} GB";
        }
        if (bytes >= 1UL << 20) return $"{bytes / (double)(1UL << 20):0.#} MB";
        return $"{bytes} bytes";
    }
}
