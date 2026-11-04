using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

/// <summary>Optional: apply Windows from an ISO to a new VHDX (automatic deploy), or create an empty VHDX (manual).</summary>
public sealed class ImageDeployService(PowerShellRunner runner, CredentialStore credentials)
{
    public Task<EditionsDto> GetEditionsAsync(string isoPath, CancellationToken ct = default) =>
        runner.WithDismAsync(() => runner.RunAsync<EditionsDto>(ScriptNames.GetWindowsEditions, new { isoPath }, ScriptAccess.Write, ct: ct), ct);

    public Task<DeployDto> CreateEmptyDiskAsync(string vhdxPath, ulong sizeBytes, CancellationToken ct = default) =>
        runner.RunAsync<DeployDto>(ScriptNames.DeployWindowsImage, new
        {
            mode = "manual",
            vhdxPath,
            sizeBytes = Mapping.S(sizeBytes),
        }, ScriptAccess.Write, ct: ct);

    /// <summary>
    /// New VHDX, GPT layout, Expand-WindowsImage, bcdboot, unattend.xml and SetupComplete.cmd. The unattend XML
    /// (with the encoded password) is DPAPI-protected and only decrypted inside the script.
    /// </summary>
    public Task<DeployDto> DeployAsync(string vhdxPath, ulong sizeBytes, string isoPath, int imageIndex, UnattendOptions unattend,
        StaticIp? staticIp = null, IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        var xml = UnattendBuilder.Build(unattend);
        return runner.WithDismAsync(() => runner.RunAsync<DeployDto>(ScriptNames.DeployWindowsImage, new
        {
            mode = "auto",
            vhdxPath,
            sizeBytes = Mapping.S(sizeBytes),
            isoPath,
            imageIndex,
            unattendBlob = credentials.ProtectStringForScript(xml),
            setupCompleteCmd = UnattendBuilder.SetupComplete(staticIp),
        }, ScriptAccess.Write, progress, ct), ct);
    }
}
