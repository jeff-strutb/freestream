using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

public sealed record GuestCredential(string UserName, string Password);

public sealed record DriverSyncResult(DriverManifest Manifest, bool RestartRequired, int PendingRebootFiles);

public enum GuestGpuState { Working, ProblemCode, VersionMismatch, NotFound }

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
        RepoFolders = files.RepoFolders.Select(r => r.Name).ToList(),
        LooseFiles = files.LooseFiles.ToList(),
        SyncedUtc = DateTimeOffset.UtcNow,
        Method = method,
        AppVersion = typeof(DriverSyncService).Assembly.GetName().Version?.ToString(3) ?? "",
    };

    /// <summary>Offline copy into the VM's VHDX. Throws ScriptFailedException with category GuestUnreadable for a locked volume.</summary>
    public async Task<DriverSyncResult> SyncOfflineAsync(Guid vmId, PartitionableGpu gpu, DriverFilesDto files,
        IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        var manifest = BuildManifest(gpu, files, ManifestMethods.Offline);
        await runner.RunRawAsync(ScriptNames.SyncGpuDriverOffline, new
        {
            mode = "sync",
            vmId = vmId.ToString(),
            repoFolders = files.RepoFolders,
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
        var manifest = BuildManifest(gpu, files, ManifestMethods.PowerShellDirect);
        var r = await runner.RunAsync<DirectSyncDto>(ScriptNames.SyncGpuDriverDirect, new
        {
            mode = "sync",
            vmId = vmId.ToString(),
            credentialBlob = credentials.ProtectForScript(credential),
            repoFolders = files.RepoFolders,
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

    /// <summary>In-guest check over PowerShell Direct: adapter OK and driver version equals the host's.</summary>
    public async Task<GuestVerification> VerifyAsync(Guid vmId, PartitionableGpu gpu, GuestCredential credential, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<VerifyDto>(ScriptNames.SyncGpuDriverDirect, new
        {
            mode = "verify",
            vmId = vmId.ToString(),
            credentialBlob = credentials.ProtectForScript(credential),
            friendlyName = gpu.FriendlyName,
        }, ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        return Evaluate(r.Devices, gpu);
    }

    public static GuestVerification Evaluate(IReadOnlyList<GuestDeviceDto> devices, PartitionableGpu gpu)
    {
        var device = devices.FirstOrDefault(d => string.Equals(d.FriendlyName, gpu.FriendlyName, StringComparison.OrdinalIgnoreCase));
        if (device is null)
            return new(GuestGpuState.NotFound, $"{gpu.FriendlyName} doesn't appear in the guest's Device Manager.", null);
        if (device.ProblemCode != 0 || !string.Equals(device.Status, "OK", StringComparison.OrdinalIgnoreCase))
            return new(GuestGpuState.ProblemCode, $"{gpu.FriendlyName} reports problem code {device.ProblemCode} ({device.Status}).", device);
        if (!string.Equals(device.DriverVersion, gpu.DriverVersion, StringComparison.OrdinalIgnoreCase))
            return new(GuestGpuState.VersionMismatch, $"Guest driver {device.DriverVersion} doesn't match host driver {gpu.DriverVersion}.", device);
        return new(GuestGpuState.Working, "GPU working", device);
    }
}
