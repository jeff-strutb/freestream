using GpuPvmManager.App.Views.Walkthroughs;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.DependencyInjection;

namespace GpuPvmManager.App.Services;

/// <summary>Opens Remote Codec–style walkthrough windows, owned by the main window and modal to it.</summary>
public sealed class WalkthroughLauncher(IServiceProvider sp, HostDriverUpdateService updates, SettingsStore settings, ShellState shell)
{
    public async Task UpdateDriverAsync(DisplayAdapter adapter)
    {
        var w = sp.GetRequiredService<DriverUpdateWindow>();
        w.Loaded += async (_, _) => await w.ViewModel.StartNewAsync(adapter);
        w.ShowDialog();
        await shell.RefreshAsync();
    }

    public async Task ResumeDriverUpdateAsync(OperationRecord op)
    {
        var w = sp.GetRequiredService<DriverUpdateWindow>();
        w.Loaded += async (_, _) => await w.ViewModel.ResumeAsync(op);
        w.ShowDialog();
        await shell.RefreshAsync();
    }

    public void DedicateGpu(VmInfo vm)
    {
        var w = sp.GetRequiredService<DedicateGpuWindow>();
        w.ViewModel.Load(vm);
        w.ShowDialog();
    }

    public void LinuxSetup(VmInfo vm)
    {
        var w = sp.GetRequiredService<LinuxSetupWindow>();
        w.ViewModel.Load(vm);
        w.ShowDialog();
    }

    /// <summary>
    /// At launch: a driver update the app restarted for comes first; otherwise first-run setup, shown until it's been
    /// finished and the host has what it needs (Remote Codec shows its first run at every launch until hosting is ready).
    /// </summary>
    public async Task AtLaunchAsync(bool resumeRequested)
    {
        if (updates.Pending is { } op)
        {
            await ResumeDriverUpdateAsync(op);
            return;
        }
        _ = resumeRequested;
        var host = shell.Snapshot?.Host;
        var ready = host is null || !host.IsServerSku || host.PolicyCompliant;
        if (settings.Current.FirstRunDone && ready) return;

        var w = sp.GetRequiredService<FirstRunWindow>();
        w.Loaded += async (_, _) => await w.ViewModel.LoadAsync();
        w.ShowDialog();
        if (w.ViewModel.UpdateDriverFor is { } adapter) await UpdateDriverAsync(adapter);
    }
}
