using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.PowerShell;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.Services;

public enum SyncOutcome { Synced, SyncedRestartNeeded, Declined }

/// <summary>
/// Driver sync with the engine's two paths: offline (VM Off; default) and PowerShell Direct (VM running, or the
/// guest volume is BitLocker-locked). Running VMs are shut down only after confirmation.
/// </summary>
public sealed class DriverSyncFlow(VmOperations ops, VmService vms, CredentialStore credentials, PowerFlow power, DialogService dialogs,
    LinuxGuestService linux, GuestProfileStore profiles)
{
    /// <summary>
    /// A Linux guest's address for SSH: remembered per VM, asked for once (R13 turns off Data Exchange, which is how
    /// Hyper-V would learn it). Null when the person cancels.
    /// </summary>
    public async Task<(string Address, int Port)?> GetLinuxAddressAsync(VmInfo vm, bool ask = false)
    {
        var p = profiles.Get(vm.Id);
        if (!ask && !string.IsNullOrWhiteSpace(p.LinuxAddress)) return (p.LinuxAddress!, p.LinuxPort);
        var typed = await dialogs.PromptTextAsync($"Where is {vm.Name} on the network?",
            "Hyper-V doesn't report a Linux guest's address with Data Exchange off. Enter its host name or IP address (add :port if SSH isn't on 22).",
            "Host name or IP address", p.LinuxAddress ?? "", "Save");
        if (typed is null) return null;
        var port = 22;
        var host = typed;
        if (typed.LastIndexOf(':') is var i and > 0 && int.TryParse(typed[(i + 1)..], out var parsed) && !typed.Contains("::", StringComparison.Ordinal))
        {
            host = typed[..i];
            port = parsed;
        }
        profiles.Update(vm.Id, x => x with { LinuxAddress = host, LinuxPort = port });
        return (host, port);
    }

    /// <summary>Starts a stopped Linux guest (after confirmation) and waits for it to boot; false if declined.</summary>
    public async Task<bool> EnsureRunningAsync(VmInfo vm, string purpose)
    {
        if (vm.IsRunning) return true;
        if (!await dialogs.ConfirmAsync($"Start {vm.Name}?", $"{vm.Name} must be running to {purpose} over SSH.", "Start")) return false;
        await vms.SetPowerAsync(vm.Id, PowerAction.Start);
        var hb = await vms.SetPowerAsync(vm.Id, PowerAction.WaitHeartbeat);
        if (!hb.Completed)
        {
            await dialogs.ShowAsync($"{vm.Name} isn't ready", hb.Reason ?? "The guest didn't finish starting.");
            return false;
        }
        return true;
    }

    private async Task<SyncOutcome> LinuxAsync(VmInfo vm, PartitionableGpu gpu, IProgress<OperationProgress>? progress)
    {
        if (!await EnsureRunningAsync(vm, "copy the drivers")) return SyncOutcome.Declined;
        if (await GetLinuxAddressAsync(vm) is not { } at) return SyncOutcome.Declined;
        var credential = GetCredential(vm);
        if (credential is null) return SyncOutcome.Declined;
        progress?.Report(new OperationProgress(null, "connect", 1, 1, 0, $"Connecting to {at.Address} over SSH"));
        await linux.SyncDriversAsync(vm with { State = VmState.Running }, gpu, at.Address, at.Port, credential, progress);
        if (await dialogs.ConfirmAsync($"Restart {vm.Name} now to finish?",
                "The new driver files are in /usr/lib/wsl/drivers. Programs pick them up after the guest restarts.",
                $"Restart {vm.Name} Now", "Later"))
        {
            var shut = await vms.SetPowerAsync(vm.Id, PowerAction.Shutdown);
            if (shut.Completed) await vms.SetPowerAsync(vm.Id, PowerAction.Start);
            return shut.Completed ? SyncOutcome.Synced : SyncOutcome.SyncedRestartNeeded;
        }
        return SyncOutcome.SyncedRestartNeeded;
    }

    /// <param name="preferDirect">Use PowerShell Direct without shutting the VM down ("Sync while running").</param>
    public async Task<SyncOutcome> SyncAsync(VmInfo vm, PartitionableGpu gpu, bool preferDirect, IProgress<OperationProgress>? progress)
    {
        if (vm.GuestOs == GuestOs.Linux) return await LinuxAsync(vm, gpu, progress);

        if (preferDirect && vm.IsRunning)
            return await DirectAsync(vm, gpu, progress);

        var wasRunning = await power.EnsureOffAsync(vm, "copy drivers offline");
        if (wasRunning is null) return SyncOutcome.Declined;

        try
        {
            await ops.SyncDriversOfflineAsync(vm with { State = VmState.Off }, gpu, progress);
        }
        catch (OperationFailedException ex) when (ex.InnerException is ScriptFailedException { Category: ScriptProtocol.Categories.GuestUnreadable })
        {
            // Guest volume locked (BitLocker): offer PowerShell Direct, which needs the VM running.
            if (!await dialogs.ConfirmAsync($"{vm.Name}'s Windows volume can't be read",
                    $"{ex.Translation.Cause} Start {vm.Name} and copy the drivers over PowerShell Direct instead? You'll be asked for the guest administrator's credentials.",
                    "Use PowerShell Direct"))
            {
                await power.RestartIfWasRunningAsync(vm.Id, wasRunning.Value);
                return SyncOutcome.Declined;
            }
            await vms.SetPowerAsync(vm.Id, PowerAction.Start);
            var hb = await vms.SetPowerAsync(vm.Id, PowerAction.WaitHeartbeat);
            if (!hb.Completed)
            {
                await dialogs.ShowAsync($"{vm.Name} isn't ready", hb.Reason ?? "The guest didn't finish starting.");
                return SyncOutcome.Declined;
            }
            return await DirectAsync(vm with { State = VmState.Running }, gpu, progress);
        }

        await power.RestartIfWasRunningAsync(vm.Id, wasRunning.Value);
        return SyncOutcome.Synced;
    }

    private async Task<SyncOutcome> DirectAsync(VmInfo vm, PartitionableGpu gpu, IProgress<OperationProgress>? progress)
    {
        var credential = GetCredential(vm);
        if (credential is null) return SyncOutcome.Declined;

        var r = await ops.SyncDriversDirectAsync(vm, gpu, credential, progress);
        var extra = r.PendingRebootFiles > 0 ? $" {r.PendingRebootFiles} locked file(s) are replaced during the restart." : "";
        if (await dialogs.ConfirmAsync($"Restart {vm.Name} now to finish?",
                $"The drivers were copied over PowerShell Direct.{extra} The new driver loads after the guest restarts.",
                $"Restart {vm.Name} Now", "Later"))
        {
            var shut = await vms.SetPowerAsync(vm.Id, PowerAction.Shutdown);
            if (!shut.Completed)
            {
                await dialogs.ShowAsync($"{vm.Name} didn't shut down", shut.Reason ?? "Restart it from inside the guest.");
                return SyncOutcome.SyncedRestartNeeded;
            }
            await vms.SetPowerAsync(vm.Id, PowerAction.Start);
            return SyncOutcome.Synced;
        }
        return SyncOutcome.SyncedRestartNeeded;
    }

    /// <summary>Remembered credentials from Credential Manager, else the native Windows credential prompt.</summary>
    public GuestCredential? GetCredential(VmInfo vm)
    {
        var remembered = credentials.Recall(vm.Id);
        if (remembered is not null) return remembered;

        var prompt = credentials.Prompt(dialogs.WindowHandle, $"Sign in to {vm.Name}",
            vm.GuestOs == GuestOs.Linux
                ? $"Enter a user on {vm.Name} who can use sudo. The app signs in over SSH."
                : $"Enter the credentials of an administrator on {vm.Name}. They're used over PowerShell Direct.");
        if (prompt is null) return null;
        if (prompt.Remember) credentials.Remember(vm.Id, prompt.Credential);
        return prompt.Credential;
    }
}
