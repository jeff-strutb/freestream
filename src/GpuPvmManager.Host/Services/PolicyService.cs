using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.PowerShell;

namespace GpuPvmManager.Host.Services;

/// <summary>R1 (Server device-assignment policy) and R2 (domain GPO caveat).</summary>
public sealed class PolicyService(PowerShellRunner runner, SettingsStore settings)
{
    /// <summary>Last gpresult-based detection; null until DetectGpoAsync has run.</summary>
    public GpoDto? LastGpo { get; private set; }

    public Task<PolicyDto> GetAsync(CancellationToken ct = default) =>
        runner.RunAsync<PolicyDto>(ScriptNames.SetDeviceAssignmentPolicy, new { action = "get" }, ScriptAccess.Read, ct: ct);

    /// <summary>Sets both values to 0 and restarts vmms (running VMs are unaffected). Call only after the user confirms.</summary>
    public async Task<PolicyDto> ApplyAsync(IProgress<ScriptProgress>? progress = null, CancellationToken ct = default)
    {
        var r = await runner.RunAsync<PolicyDto>(ScriptNames.SetDeviceAssignmentPolicy, new { action = "apply" },
            ScriptAccess.Write, progress, ct).ConfigureAwait(false);
        settings.Update(s => s with { DevicePolicyAppliedUtc = DateTimeOffset.UtcNow });
        return r;
    }

    /// <summary>Runs gpresult on a domain-joined host (slow: seconds). Cached in LastGpo.</summary>
    public async Task<GpoDto> DetectGpoAsync(CancellationToken ct = default)
    {
        LastGpo = await runner.RunAsync<GpoDto>(ScriptNames.SetDeviceAssignmentPolicy, new { action = "detectGpo" },
            ScriptAccess.Read, ct: ct).ConfigureAwait(false);
        return LastGpo;
    }

    /// <summary>
    /// R2 read-back: the app applied R1 earlier but the values are no longer 0, so a Group Policy refresh reverted them.
    /// </summary>
    public bool WasRevertedByPolicyRefresh(bool policyCompliantNow) =>
        !policyCompliantNow && settings.Current.DevicePolicyAppliedUtc is not null;
}
