using GpuPvmManager.Core.Models;

namespace GpuPvmManager.Core.Drivers;

/// <summary>Compares a VM's manifest with the host's current driver for its assigned GPU.</summary>
public static class DriverSyncEvaluator
{
    /// <param name="assignedGpu">Host GPU matching the VM's adapter instance path; null if no adapter or path missing on host.</param>
    /// <param name="hasAdapter">VM has a GPU partition adapter.</param>
    /// <param name="manifest">Guest manifest, or the host mirror when the guest can't be read.</param>
    /// <param name="manifestReadable">False when neither the guest manifest nor a host mirror could be read
    /// but a sync may have happened (guest locked / VM running with no mirror).</param>
    /// <param name="waitingForWindows">Created for a manual install and not synced yet.</param>
    public static DriverSyncStatus Evaluate(
        bool hasAdapter,
        PartitionableGpu? assignedGpu,
        DriverManifest? manifest,
        bool manifestReadable,
        bool waitingForWindows)
    {
        if (!hasAdapter) return DriverSyncStatus.NotApplicable;
        if (manifest is null)
        {
            if (waitingForWindows) return DriverSyncStatus.WaitingForWindowsInstallation;
            return manifestReadable ? DriverSyncStatus.NeverSynced : DriverSyncStatus.CantRead;
        }

        // Adapter points at a GPU the host no longer has: compliance flags it; a sync can't be judged.
        if (assignedGpu is null) return DriverSyncStatus.DifferentGpu;

        if (!string.Equals(manifest.GpuPnpId, assignedGpu.PnpId, StringComparison.OrdinalIgnoreCase))
            return DriverSyncStatus.DifferentGpu;

        var versionMatches = string.Equals(manifest.DriverVersion, assignedGpu.DriverVersion, StringComparison.OrdinalIgnoreCase);
        var dateMatches = string.Equals(manifest.DriverDate, assignedGpu.DriverDate.ToString("yyyy-MM-dd"), StringComparison.Ordinal);
        var folderMatches = string.IsNullOrEmpty(assignedGpu.DriverPackageFolder)
            || manifest.RepoFolders.Contains(assignedGpu.DriverPackageFolder, StringComparer.OrdinalIgnoreCase);

        if (!(versionMatches && dateMatches && folderMatches)) return DriverSyncStatus.HostDriverUpdated;

        // A Windows guest needs AMD's OpenGL driver copied as well; syncs before the app copied it recorded none.
        var windowsCopy = manifest.Method is ManifestMethods.Offline or ManifestMethods.PowerShellDirect or ManifestMethods.External;
        if (windowsCopy && PciIds.Vendor(assignedGpu.PnpId) == GpuVendor.Amd && manifest.OpenGlFolders.Count == 0)
            return DriverSyncStatus.NoOpenGl;
        return DriverSyncStatus.UpToDate;
    }

    public static bool NeedsSync(DriverSyncStatus s) => s is
        DriverSyncStatus.HostDriverUpdated or DriverSyncStatus.DifferentGpu or
        DriverSyncStatus.NeverSynced or DriverSyncStatus.CantRead or DriverSyncStatus.NoOpenGl;

    public static string Describe(DriverSyncStatus s) => s switch
    {
        DriverSyncStatus.NotApplicable => "No GPU",
        DriverSyncStatus.UpToDate => "Up to date",
        DriverSyncStatus.HostDriverUpdated => "Host driver updated",
        DriverSyncStatus.DifferentGpu => "Different GPU",
        DriverSyncStatus.NeverSynced => "Never synced",
        DriverSyncStatus.WaitingForWindowsInstallation => "Waiting for Windows installation",
        DriverSyncStatus.CantRead => "Can't read",
        DriverSyncStatus.NoOpenGl => "No OpenGL driver",
        _ => s.ToString(),
    };
}

/// <summary>A host GPU whose driver version changed since the last launch.</summary>
public sealed record DriverChange(string PnpId, string FriendlyName, string OldVersion, string NewVersion);

public static class DriverChangeDetector
{
    /// <summary>Returns GPUs whose driver version differs from the last-seen map. GPUs never seen before are not changes.</summary>
    public static IReadOnlyList<DriverChange> Detect(
        IReadOnlyDictionary<string, string> lastSeen, IEnumerable<PartitionableGpu> gpus)
    {
        var changes = new List<DriverChange>();
        foreach (var g in gpus)
        {
            var key = lastSeen.Keys.FirstOrDefault(k => string.Equals(k, g.PnpId, StringComparison.OrdinalIgnoreCase));
            if (key is null) continue;
            var old = lastSeen[key];
            if (!string.Equals(old, g.DriverVersion, StringComparison.OrdinalIgnoreCase))
                changes.Add(new DriverChange(g.PnpId, g.FriendlyName, old, g.DriverVersion));
        }
        return changes;
    }
}
