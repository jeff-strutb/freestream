using GpuPvmManager.Core.Drivers;
using Microsoft.Extensions.Logging;

namespace GpuPvmManager.Host.Services;

/// <summary>
/// Host-side mirror of each VM's driver manifest (%ProgramData%\GpuPvmManager\vms\&lt;VMId&gt;.json), used when
/// the guest can't be read, plus the "waiting for Windows installation" marker for manual installs.
/// </summary>
public sealed class ManifestStore(AppPaths paths, ILogger<ManifestStore> log)
{
    private string MirrorPath(Guid vmId) => Path.Combine(paths.Vms, $"{vmId}.json");
    private string WaitingPath(Guid vmId) => Path.Combine(paths.Vms, $"{vmId}.waiting");

    public DriverManifest? ReadMirror(Guid vmId)
    {
        var p = MirrorPath(vmId);
        if (!File.Exists(p)) return null;
        try
        {
            return DriverManifest.Parse(File.ReadAllText(p));
        }
        catch (System.Text.Json.JsonException ex)
        {
            log.LogWarning(ex, "Manifest mirror {Path} is invalid", p);
            return null;
        }
    }

    public void WriteMirror(Guid vmId, DriverManifest manifest)
    {
        AtomicFile.WriteAllText(MirrorPath(vmId), manifest.ToJson());
        ClearWaiting(vmId);
    }

    public void DeleteMirror(Guid vmId)
    {
        var p = MirrorPath(vmId);
        if (File.Exists(p)) File.Delete(p);
    }

    public bool IsWaitingForWindows(Guid vmId) => File.Exists(WaitingPath(vmId));

    public void MarkWaitingForWindows(Guid vmId) => AtomicFile.WriteAllText(WaitingPath(vmId), DateTimeOffset.UtcNow.ToString("o"));

    public void ClearWaiting(Guid vmId)
    {
        var p = WaitingPath(vmId);
        if (File.Exists(p)) File.Delete(p);
    }
}
