using GpuPvmManager.Core.Models;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.Services;

/// <summary>
/// Gets a VM to Off before a change that needs it (R3), and restarts it afterwards only if it was running.
/// Shut down is graceful (Stop-VM, timeout from Settings); Turn off is offered only after that fails, behind a
/// second confirmation.
/// </summary>
public sealed class PowerFlow(VmService vms, DialogService dialogs)
{
    /// <returns>Null if the user declined; otherwise whether the VM was running before.</returns>
    public async Task<bool?> EnsureOffAsync(VmInfo vm, string purpose = "apply these changes")
    {
        switch (vm.State)
        {
            case VmState.Off:
                return false;

            case VmState.Saved:
                if (!await dialogs.ConfirmAsync($"{vm.Name} is saved",
                        $"A saved virtual machine isn't off. Delete its saved state to {purpose}? Anything in its memory is lost.",
                        "Delete Saved State", destructive: true))
                    return null;
                await vms.SetPowerAsync(vm.Id, PowerAction.DeleteSavedState);
                return false;

            default:
                if (!await dialogs.ConfirmAsync($"{vm.Name} is {Describe(vm.State)}",
                        $"{vm.Name} is {Describe(vm.State)}. Shut it down to {purpose}?", "Shut Down"))
                    return null;
                var r = await vms.SetPowerAsync(vm.Id, PowerAction.Shutdown);
                if (r.Completed && r.State == "Off") return true;

                if (!await dialogs.ConfirmAsync($"{vm.Name} didn't shut down",
                        $"{r.Reason ?? "The guest didn't shut down."} Turn it off instead? Unsaved work in the guest is lost.",
                        "Turn Off", destructive: true))
                    return null;
                await vms.SetPowerAsync(vm.Id, PowerAction.TurnOff);
                return true;
        }
    }

    /// <summary>
    /// Several VMs at once (a host restart or a driver install): one confirmation, graceful Shut down for each, then
    /// Turn off behind a second confirmation for any that didn't stop. False if the person declines.
    /// </summary>
    public async Task<bool> EnsureAllOffAsync(IReadOnlyList<VmInfo> list, string reason)
    {
        var running = list.Where(v => v.State is not VmState.Off).ToList();
        if (running.Count == 0) return true;
        var names = string.Join(", ", running.Select(v => v.Name));
        if (!await dialogs.ConfirmAsync(running.Count == 1 ? $"Shut down {names}?" : $"Shut down {running.Count} virtual machines?",
                $"{reason} {names} {(running.Count == 1 ? "is" : "are")} shut down first.", "Shut Down"))
            return false;
        var stuck = new List<VmInfo>();
        foreach (var vm in running)
        {
            if (vm.State == VmState.Saved) { await vms.SetPowerAsync(vm.Id, PowerAction.DeleteSavedState); continue; }
            var r = await vms.SetPowerAsync(vm.Id, PowerAction.Shutdown);
            if (!r.Completed || r.State != "Off") stuck.Add(vm);
        }
        if (stuck.Count == 0) return true;
        var stuckNames = string.Join(", ", stuck.Select(v => v.Name));
        if (!await dialogs.ConfirmAsync($"{stuckNames} didn't shut down",
                "Turn them off instead? Unsaved work in those guests is lost.", "Turn Off", destructive: true))
            return false;
        foreach (var vm in stuck) await vms.SetPowerAsync(vm.Id, PowerAction.TurnOff);
        return true;
    }

    public Task RestartIfWasRunningAsync(Guid vmId, bool wasRunning) =>
        wasRunning ? vms.SetPowerAsync(vmId, PowerAction.Start) : Task.CompletedTask;

    public static string Describe(VmState s) => s switch
    {
        VmState.Off => "off",
        VmState.Running => "running",
        VmState.Saved => "saved",
        VmState.Paused => "paused",
        VmState.Starting => "starting",
        VmState.Stopping => "stopping",
        VmState.Saving => "saving",
        VmState.Pausing => "pausing",
        VmState.Resuming => "resuming",
        VmState.Reset => "resetting",
        _ => "busy",
    };
}
