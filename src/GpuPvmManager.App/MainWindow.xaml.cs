using System.Windows;
using GpuPvmManager.App.Services;
using GpuPvmManager.App.Views;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Host.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wpf.Ui;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GpuPvmManager.App;

/// <summary>
/// Shell: Mica, custom title bar, NavigationView. On launch it runs the startup checks (blocking the app with
/// the fix if they fail), dismounts anything an interrupted operation left mounted and offers Resume or Roll
/// back, detects host driver updates, and checks for a Group Policy reverting R1.
/// </summary>
public partial class MainWindow : FluentWindow
{
    private readonly IServiceProvider _sp = App.Services;
    private readonly ILogger<MainWindow> _log;
    private OperationRecord? _recovering;

    public MainWindow()
    {
        InitializeComponent();
        _log = _sp.GetRequiredService<ILogger<MainWindow>>();
        AppTitleBar.Title = $"GPU-P VM Manager · {(App.IsDemo ? DemoData.HostName : Environment.MachineName)}";
        Nav.SetServiceProvider(_sp);
        _sp.GetRequiredService<IContentDialogService>().SetDialogHost(DialogHost);
        _sp.GetRequiredService<ShellState>().CreateStatusChanged += (_, status) => ShowCreateStatus(status);
    }

    private CreateStatus? _create;

    private void ShowCreateStatus(CreateStatus s)
    {
        _create = s;
        var running = s.Phase == CreatePhase.Running;
        // A created VM with something to say has a problem to look at.
        var attention = s.Phase == CreatePhase.Succeeded && !string.IsNullOrEmpty(s.Text);
        CreateBar.Severity = s.Phase switch
        {
            CreatePhase.Succeeded => attention ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            CreatePhase.Failed => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational,
        };
        CreateBar.Title = s.Phase switch
        {
            CreatePhase.Succeeded => attention ? $"{s.Name} needs attention" : $"{s.Name} is ready",
            CreatePhase.Failed => $"{s.Name} wasn't created",
            _ => $"Creating {s.Name}",
        };
        CreateBar.Message = running ? $"{s.Text} Keep this app open until it finishes." : s.Text;
        CreateBar.IsClosable = !running;
        CreateProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CreateProgress.Value = s.Percent;
        CreateButton.Content = s.Phase switch
        {
            CreatePhase.Succeeded => "Open Virtual Machine",
            CreatePhase.Failed => "View Details",
            _ => "View Progress",
        };
        CreateBar.IsOpen = true;
    }

    private void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_create is null) return;
        if (_create.Phase == CreatePhase.Succeeded)
        {
            CreateBar.IsOpen = false;
            NavigateTo(typeof(VmDetailsPage), _create.VmId);
        }
        else NavigateTo(typeof(NewVmPage));
    }

    /// <summary>Opens a page; for VmDetailsPage the VM is passed through ShellState.SelectedVmId.</summary>
    public void NavigateTo(Type page, Guid? vmId = null)
    {
        if (vmId is not null) _sp.GetRequiredService<ShellState>().SelectedVmId = vmId;
        Nav.Navigate(page);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SystemThemeWatcher.Watch(this);
        await StartupAsync();
    }

    private async Task StartupAsync()
    {
        StartupBar.IsOpen = false;
        StartupProgressBar.Message = "Checking Hyper-V";
        StartupProgressBar.IsOpen = true;
        try
        {
            if (App.IsDemo)
            {
                // Sample data only: no checks, recovery, driver detection, walkthroughs or policy reads.
                Nav.IsEnabled = true;
                Nav.Navigate(typeof(VirtualMachinesPage));
                await _sp.GetRequiredService<ShellState>().RefreshAsync();
                return;
            }

            var check = await _sp.GetRequiredService<StartupChecks>().RunAsync();
            if (!check.Passed)
            {
                StartupBar.Title = check.Title;
                StartupBar.Message = check.Fix is null ? check.Message : $"{check.Message} {check.Fix}";
                StartupBar.IsOpen = true;
                Nav.IsEnabled = false;
                return;
            }

            Nav.IsEnabled = true;

            // Crash safety: dismount first, then offer Resume or Roll back.
            var interrupted = await _sp.GetRequiredService<VmOperations>().RecoverAsync();
            ShowRecovery(interrupted.FirstOrDefault(o => o.Kind != OperationKinds.HostDriverUpdate));

            StartupProgressBar.Message = "Reading the host and virtual machines";
            Nav.Navigate(typeof(VirtualMachinesPage));

            var shell = _sp.GetRequiredService<ShellState>();
            var snap = await shell.RefreshAsync();
            var inventory = _sp.GetRequiredService<InventoryService>();
            shell.DriverChanges = inventory.DetectDriverChanges(snap.Host);
            ShowDriverChanges(snap);
            StartupProgressBar.IsOpen = false;

            // A driver update the app restarted for, or first-run setup (after the window has painted).
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await _sp.GetRequiredService<WalkthroughLauncher>().AtLaunchAsync(App.ResumeDriverUpdate);

            var policy = _sp.GetRequiredService<PolicyService>();
            if (snap.Host.IsServerSku && snap.Host.IsDomainJoined)
            {
                var gpo = await policy.DetectGpoAsync();
                if (gpo.ManagedByGpo || gpo.Detail is not null)
                {
                    PolicyBar.Message = gpo.ManagedByGpo
                        ? "A domain Group Policy manages HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\HyperV. The next policy refresh can revert the GPU partitioning fix; ask a domain administrator to set RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment to 0 in the GPO."
                        : gpo.Detail ?? "";
                    PolicyBar.IsOpen = true;
                }
            }
            if (snap.Host.IsServerSku && policy.WasRevertedByPolicyRefresh(snap.Host.PolicyCompliant))
            {
                PolicyBar.Message = "The device-assignment policy was applied earlier but has been reverted, most likely by a Group Policy refresh. GPU virtual machines will fail to start until it's fixed on the Host page.";
                PolicyBar.Severity = InfoBarSeverity.Error;
                PolicyBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Startup failed");
            ShowShellError(ex);
        }
        finally
        {
            StartupProgressBar.IsOpen = false;
        }
    }

    private async void CheckAgain_Click(object sender, RoutedEventArgs e) => await StartupAsync();

    private void ShowShellError(Exception ex)
    {
        var info = ErrorInfo.From(ex);
        ShellErrorBar.Title = info.Title;
        ShellErrorBar.Message = info.Message;
        ShellErrorBar.IsOpen = true;
    }

    // ---------------------------------------------------------------- recovery

    private void ShowRecovery(OperationRecord? op)
    {
        _recovering = op;
        if (op is null)
        {
            RecoveryBar.IsOpen = false;
            return;
        }
        var step = op.CurrentStep?.Title ?? op.FirstUnfinished?.Title ?? "a step";
        RecoveryBar.Title = $"{op.Title} was interrupted";
        RecoveryBar.Message = $"The app closed during {step} on {op.StartedUtc.LocalDateTime:g}. Anything it had mounted has been dismounted.";
        ResumeButton.Visibility = VmOperations.CanResume(op) ? Visibility.Visible : Visibility.Collapsed;
        RollBackButton.Content = op.Kind == OperationKinds.CreateVm ? "Roll _back" : "_Dismiss";
        RecoveryBar.IsOpen = true;
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (_recovering is not { } op) return;
        var ops = _sp.GetRequiredService<VmOperations>();
        var shell = _sp.GetRequiredService<ShellState>();
        var dialogs = _sp.GetRequiredService<DialogService>();
        RecoveryBar.IsOpen = false;
        try
        {
            var snap = await shell.RefreshAsync();
            switch (op.Kind)
            {
                case OperationKinds.CreateVm:
                    await ops.ResumeCreateAsync(op, snap, () => dialogs.ConfirmAsync("Allow GPU partitioning on this server?",
                        "Sets the device-assignment policy values to 0 and restarts the Hyper-V Virtual Machine Management service. Running virtual machines aren't affected.",
                        "Allow and Restart Service"));
                    break;
                case OperationKinds.DriverSync:
                case OperationKinds.ModifyVm:
                    // Re-open the virtual machine: its compliance check lists exactly what's still needed,
                    // each with a Fix, and nothing is mounted any more.
                    ops.Abandon(op);
                    if (op.VmId is { } vmId) NavigateTo(typeof(VmDetailsPage), vmId);
                    break;
                default:
                    ops.Abandon(op);
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowShellError(ex);
        }
        ShowRecovery(_sp.GetRequiredService<OperationJournal>().Interrupted.FirstOrDefault());
    }

    private async void RollBack_Click(object sender, RoutedEventArgs e)
    {
        if (_recovering is not { } op) return;
        var ops = _sp.GetRequiredService<VmOperations>();
        var dialogs = _sp.GetRequiredService<DialogService>();
        try
        {
            if (op.Kind == OperationKinds.CreateVm)
            {
                if (!await dialogs.ConfirmAsync("Remove partially created virtual machine?",
                        "Deletes only what that run created: " + Describe(op.Created), "Remove", destructive: true))
                    return;
                await ops.RollBackAsync(op);
            }
            else
                ops.Abandon(op);
            ShowRecovery(_sp.GetRequiredService<OperationJournal>().Interrupted.FirstOrDefault());
        }
        catch (Exception ex)
        {
            ShowShellError(ex);
        }
    }

    private static string Describe(CreatedResources c)
    {
        var parts = new List<string>();
        if (c.VmId is not null) parts.Add("the virtual machine");
        parts.AddRange(c.VhdxPaths);
        parts.AddRange(c.Folders);
        return parts.Count == 0 ? "nothing yet." : string.Join(", ", parts) + ".";
    }

    // ---------------------------------------------------------------- driver updates

    private void ShowDriverChanges(InventorySnapshot snap)
    {
        var changes = _sp.GetRequiredService<ShellState>().DriverChanges;
        if (changes.Count == 0) return;
        var lines = changes.Select(c =>
        {
            var n = InventoryService.VmsNeedingSync(snap, c).Count;
            return $"The {c.FriendlyName} driver changed from {c.OldVersion} to {c.NewVersion}. {n} virtual machine{(n == 1 ? " needs" : "s need")} a driver sync.";
        });
        DriverChangeBar.Title = "Host GPU driver updated";
        DriverChangeBar.Message = string.Join(" ", lines);
        SyncAllButton.IsEnabled = changes.Any(c => InventoryService.VmsNeedingSync(snap, c).Count > 0);
        DriverChangeBar.IsOpen = true;
    }

    /// <summary>Processes each VM in turn; running VMs are shut down only after confirmation.</summary>
    private async void SyncAll_Click(object sender, RoutedEventArgs e)
    {
        var shell = _sp.GetRequiredService<ShellState>();
        var flow = _sp.GetRequiredService<DriverSyncFlow>();
        SyncAllButton.IsEnabled = false;
        SyncAllProgress.Visibility = Visibility.Visible;
        var failures = new List<string>();
        try
        {
            var snap = await shell.RefreshAsync();
            var targets = shell.DriverChanges.SelectMany(c => InventoryService.VmsNeedingSync(snap, c)).DistinctBy(v => v.Id).ToList();
            for (var i = 0; i < targets.Count; i++)
            {
                var vm = targets[i];
                var n = i + 1;
                var gpu = snap.Host.FindGpu(vm.Gpu!.InstancePath)!;
                SyncAllText.Text = $"{vm.Name} ({n} of {targets.Count})";
                SyncAllBar.Value = i * 100.0 / targets.Count;
                try
                {
                    var outcome = await flow.SyncAsync(vm, gpu, preferDirect: false,
                        Ui.Progress<OperationProgress>(Dispatcher, p => SyncAllText.Text = $"{vm.Name} ({n} of {targets.Count}): {p.Text}"));
                    if (outcome == SyncOutcome.Declined) failures.Add($"{vm.Name}: skipped");
                }
                catch (Exception ex)
                {
                    failures.Add($"{vm.Name}: {ErrorInfo.From(ex).Title}");
                }
            }
            SyncAllBar.Value = 100;
            await shell.RefreshAsync();
            DriverChangeBar.Severity = failures.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            DriverChangeBar.Message = failures.Count == 0
                ? "Every GPU virtual machine is up to date."
                : "Some virtual machines weren't synced: " + string.Join("; ", failures);
            if (failures.Count == 0) shell.DriverChanges = [];
        }
        catch (Exception ex)
        {
            DriverChangeBar.Severity = InfoBarSeverity.Error;
            DriverChangeBar.Message = ErrorInfo.From(ex).Title;
        }
        finally
        {
            SyncAllProgress.Visibility = Visibility.Collapsed;
            SyncAllButton.IsEnabled = failures.Count > 0;
        }
    }
}
