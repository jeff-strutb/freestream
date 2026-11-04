using System.Security.Principal;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

public sealed record StartupCheckResult(bool Passed, string Title, string Message, string? Fix);

/// <summary>
/// Startup checks that block the app with an InfoBar and a fix if they fail:
/// elevated; Hyper-V role/feature installed; vmms running; Windows PowerShell 5.1 present and imports Hyper-V.
/// </summary>
public sealed class StartupChecks(PowerShellRunner runner)
{
    public async Task<StartupCheckResult> RunAsync(CancellationToken ct = default)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return new(false, "GPU-P VM Manager isn't running as administrator",
                    "Every Hyper-V change needs administrator rights.",
                    "Close the app and open it again; accept the User Account Control prompt.");
        }

        if (!File.Exists(AppPaths.PowerShellExe))
            return new(false, "Windows PowerShell 5.1 wasn't found",
                $"{AppPaths.PowerShellExe} doesn't exist.",
                "Windows PowerShell 5.1 ships with Windows. Repair Windows with DISM /Online /Cleanup-Image /RestoreHealth.");

        PrerequisitesDto p;
        try
        {
            p = await runner.RunAsync<PrerequisitesDto>(ScriptNames.TestPrerequisites, new { }, ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        }
        catch (ScriptFailedException ex)
        {
            return new(false, "Windows PowerShell couldn't run the prerequisite check", ex.Message, null);
        }

        if (!p.HyperVInstalled)
            return new(false, "Hyper-V isn't installed",
                p.IsServerSku ? "The Hyper-V role isn't installed on this server." : "The Hyper-V feature isn't turned on.",
                $"Run in an elevated PowerShell, then restart: {p.HyperVInstallHint}");
        if (!p.VmmsExists || !p.VmmsRunning)
            return new(false, "The Hyper-V Virtual Machine Management service isn't running",
                "The vmms service must be running to manage virtual machines.",
                "Run in an elevated PowerShell: Start-Service vmms");
        if (!p.ModuleImports)
            return new(false, "The Hyper-V PowerShell module can't be loaded",
                p.ModuleError ?? "Import-Module Hyper-V failed.",
                p.IsServerSku
                    ? "Run in an elevated PowerShell: Install-WindowsFeature Hyper-V-PowerShell"
                    : "Run in an elevated PowerShell: Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-Management-PowerShell");

        return new(true, "Ready", "", null);
    }
}
