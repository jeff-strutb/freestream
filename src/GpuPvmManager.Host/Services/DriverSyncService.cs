using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

public sealed record GuestCredential(string UserName, string Password);

public sealed record DriverSyncResult(DriverManifest Manifest, bool RestartRequired, int PendingRebootFiles);

public enum GuestGpuState { Working, ProblemCode, VersionMismatch, NoDirect3D, NotFound }

public sealed record GuestVerification(GuestGpuState State, string Message, GuestDeviceDto? Device);

/// <summary>
/// Driver copy engine (R11). Both paths work from the same host file list and write the same manifest:
/// offline VHDX copy (VM Off, default) and PowerShell Direct (VM Running, or guest volume BitLocker-locked).
/// </summary>
public sealed class DriverSyncService(PowerShellRunner runner, ManifestStore manifests, CredentialStore credentials)
{
    public Task<DriverFilesDto> EnumerateAsync(PartitionableGpu gpu, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default) =>
        runner.RunAsync<DriverFilesDto>(ScriptNames.GetGpuDriverFiles, new { pnpId = gpu.PnpId }, ScriptAccess.Read, progress, ct);

    public static DriverManifest BuildManifest(PartitionableGpu gpu, DriverFilesDto files, string method) => new()
    {
        GpuPnpId = gpu.PnpId,
        FriendlyName = gpu.FriendlyName,
        DriverVersion = files.DriverVersion,
        DriverDate = files.DriverDate ?? gpu.DriverDate.ToString("yyyy-MM-dd"),
        InfName = files.InfName,
        RepoFolders = WindowsFolders(files).Select(r => r.Name).ToList(),
        LooseFiles = files.LooseFiles.ToList(),
        OpenGlFolders = files.OpenGlFolders ?? [],
        SyncedUtc = DateTimeOffset.UtcNow,
        Method = method,
        AppVersion = typeof(DriverSyncService).Assembly.GetName().Version?.ToString(3) ?? "",
    };

    /// <summary>
    /// The folders a Windows guest needs: the GPU's own packages and AMD's separate OpenGL/OpenCL/Vulkan packages.
    /// </summary>
    public static RepoFolderDto[] WindowsFolders(DriverFilesDto files) => [.. files.RepoFolders, .. files.ComponentFolders ?? []];

    /// <summary>
    /// Refuses to copy an AMD driver with no OpenGL driver in it: the guest would run Direct3D but fail every OpenGL
    /// program with "LoadLibrary failed with error 126".
    /// </summary>
    public static void RequireOpenGl(PartitionableGpu gpu, DriverFilesDto files)
    {
        if (PciIds.Vendor(gpu.PnpId) == GpuVendor.Amd && (files.OpenGlFolders ?? []).Length == 0)
            throw new InvalidOperationException(
                $"The host's driver for {gpu.FriendlyName} has no OpenGL driver (atio6axx.dll) in the display package or in an " +
                "AMD OpenGL package (amdogl), so OpenGL programs in the guest would fail with error 126. Select Update Driver " +
                "on the Host page, which installs AMD's OpenGL package, then copy the drivers again.");
    }

    /// <summary>Offline copy into the VM's VHDX. Throws ScriptFailedException with category GuestUnreadable for a locked volume.</summary>
    public async Task<DriverSyncResult> SyncOfflineAsync(Guid vmId, PartitionableGpu gpu, DriverFilesDto files,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        RequireOpenGl(gpu, files);
        var manifest = BuildManifest(gpu, files, ManifestMethods.Offline);
        await runner.RunRawAsync(ScriptNames.SyncGpuDriverOffline, new
        {
            mode = "sync",
            vmId = vmId.ToString(),
            repoFolders = WindowsFolders(files),
            looseFiles = files.LooseFiles,
            manifestJson = manifest.ToJson(),
            previousManifestJson = manifests.ReadMirror(vmId)?.ToJson(),
        }, ScriptAccess.Write, progress, ct).ConfigureAwait(false);
        manifests.WriteMirror(vmId, manifest);
        return new DriverSyncResult(manifest, RestartRequired: false, PendingRebootFiles: 0);
    }

    /// <summary>PowerShell Direct copy into a running guest; the guest must be restarted to finish.</summary>
    public async Task<DriverSyncResult> SyncDirectAsync(Guid vmId, PartitionableGpu gpu, DriverFilesDto files, GuestCredential credential,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        RequireOpenGl(gpu, files);
        var manifest = BuildManifest(gpu, files, ManifestMethods.PowerShellDirect);
        var r = await runner.RunAsync<DirectSyncDto>(ScriptNames.SyncGpuDriverDirect, new
        {
            mode = "sync",
            vmId = vmId.ToString(),
            credentialBlob = credentials.ProtectForScript(credential),
            repoFolders = WindowsFolders(files),
            looseFiles = files.LooseFiles,
            manifestJson = manifest.ToJson(),
            previousManifestJson = manifests.ReadMirror(vmId)?.ToJson(),
        }, ScriptAccess.Write, progress, ct).ConfigureAwait(false);
        manifests.WriteMirror(vmId, manifest);
        return new DriverSyncResult(manifest, r.RestartRequired, r.PendingReboot);
    }

    /// <summary>Removes only the driver files the app copied (from the manifest). VM must be Off.</summary>
    public async Task RemoveOfflineAsync(Guid vmId, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        await runner.RunRawAsync(ScriptNames.SyncGpuDriverOffline, new
        {
            mode = "remove",
            vmId = vmId.ToString(),
            previousManifestJson = manifests.ReadMirror(vmId)?.ToJson(),
        }, ScriptAccess.Write, progress, ct).ConfigureAwait(false);
        manifests.DeleteMirror(vmId);
    }

    /// <summary>
    /// Whether Windows has finished its first start, over PowerShell Direct. Microsoft documents IMAGE_STATE_COMPLETE as the
    /// specialize and oobeSystem passes having finished. Throws until the guest accepts the account.
    /// </summary>
    public async Task<bool> FirstStartFinishedAsync(Guid vmId, GuestCredential credential, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<GuestSetupDto>(ScriptNames.SyncGpuDriverDirect, new
        {
            mode = "ready",
            vmId = vmId.ToString(),
            credentialBlob = credentials.ProtectForScript(credential),
        }, ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        return r.ImageState == "IMAGE_STATE_COMPLETE";
    }

    /// <summary>In-guest check over PowerShell Direct: adapter OK, the host's current driver copied in, and Direct3D can use it.</summary>
    public async Task<GuestVerification> VerifyAsync(Guid vmId, PartitionableGpu gpu, GuestCredential credential, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<VerifyDto>(ScriptNames.SyncGpuDriverDirect, new
        {
            mode = "verify",
            vmId = vmId.ToString(),
            credentialBlob = credentials.ProtectForScript(credential),
            friendlyName = gpu.FriendlyName,
        }, ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        return Evaluate(r, gpu.FriendlyName, gpu.DriverVersion);
    }

    /// <summary>
    /// The device's own driver version isn't compared: a partitioned GPU runs Microsoft's Virtual Render Driver, which carries
    /// Windows's version. What came from the host is what the guest's manifest records.
    /// </summary>
    public static GuestVerification Evaluate(VerifyDto guest, string friendlyName, string hostDriver)
    {
        var device = guest.Devices.FirstOrDefault(d => string.Equals(d.FriendlyName, friendlyName, StringComparison.OrdinalIgnoreCase));
        if (device is null)
            return new(GuestGpuState.NotFound, $"{friendlyName} doesn't appear in the guest's Device Manager.", null);
        if (device.ProblemCode != 0 || !string.Equals(device.Status, "OK", StringComparison.OrdinalIgnoreCase))
            return new(GuestGpuState.ProblemCode, $"{friendlyName} reports problem code {device.ProblemCode} ({device.Status}).", device);
        if (string.IsNullOrEmpty(guest.GuestDriverVersion))
            return new(GuestGpuState.VersionMismatch, $"The guest has no record of the host's GPU driver being copied in.", device);
        if (!string.Equals(guest.GuestDriverVersion, hostDriver, StringComparison.OrdinalIgnoreCase))
            return new(GuestGpuState.VersionMismatch, $"The guest has host driver {guest.GuestDriverVersion}, but the host now has {hostDriver}.", device);
        return guest.D3d switch
        {
            "hardware" => new(GuestGpuState.Working, $"GPU working: {friendlyName} with host driver {hostDriver}.", device),
            "none" => new(GuestGpuState.NoDirect3D, $"{friendlyName} is in the guest with host driver {hostDriver}, but Direct3D can't use it.", device),
            _ => new(GuestGpuState.Working, $"{friendlyName} is in the guest with host driver {hostDriver}. The app couldn't check Direct3D.", device),
        };
    }
}
