using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.ViewModels.Walkthroughs;

/// <summary>
/// Host GPU driver update walkthrough. Pages: 0 What happens, 1 Progress, 2 Restart, 3 Virtual machines, 4 Done.
/// After each restart the app relaunches and opens this at Progress, which continues the journaled operation.
/// </summary>
public sealed partial class DriverUpdateViewModel(
    HostDriverUpdateService updates,
    VendorDriverService vendors,
    ShellState shell,
    PowerFlow power,
    DriverSyncFlow sync,
    DialogService dialogs) : WalkthroughViewModel
{
    private const int Overview = 0, Progress = 1, Restart = 2, Machines = 3, Done = 4;
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private OperationRecord? _op;
    private DisplayAdapter? _adapter;
    private DriverCheck? _check;
    private string? _localPackage;
    private HostDriverUpdateState? _state;

    public ObservableCollection<StepItem> Steps { get; } = StepItem.From(HostDriverSteps.All);
    public ObservableCollection<string> VmNames { get; } = [];

    [ObservableProperty] private string _gpuName = "";
    [ObservableProperty] private string _versionLine = "";
    [ObservableProperty] private string _unavailable = "";
    [ObservableProperty] private bool _isServer;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private RestartKind _restartKind;
    [ObservableProperty] private string _restartNotice = "";
    [ObservableProperty] private string _doneDetail = "";
    [ObservableProperty] private bool _vmsSynced;

    public override int PageCount => 5;
    public override string WindowTitle => "Update GPU Driver";
    public override string LeftText => PageIndex switch { Overview => "Not Now", Machines => "Later", _ => "Back" };
    public override bool LeftVisible => !IsBusy && PageIndex is Overview or Machines;
    public override string RightText => PageIndex switch { Overview => "Update Driver", Machines => "Continue", _ => "Done" };
    public override bool RightVisible => PageIndex is Overview or Done || (PageIndex == Machines && VmsSynced);
    public override bool RightEnabled => !IsBusy && (PageIndex != Overview || CanStart);

    public bool CanStart => _check?.Latest is not null && _check.UpdateAvailable || _localPackage is not null;
    public string RestartTitle => RestartKind switch
    {
        RestartKind.FirmwareSecureBootOff => "Turn off Secure Boot",
        RestartKind.FirmwareSecureBootOn => "Turn Secure Boot back on",
        _ => "Restart to continue",
    };
    public string RestartBody => RestartKind switch
    {
        RestartKind.FirmwareSecureBootOff => "Windows can't install the edited driver while Secure Boot is on, and only you can change it, in the firmware. The PC restarts straight into its setup screen.",
        RestartKind.FirmwareSecureBootOn => "The driver is installed and test signing is off. Restart into the firmware once more and turn Secure Boot back on.",
        _ => "Test signing takes effect after a restart. Nothing else to do: sign in again and the update carries on.",
    };
    public string RestartFirmwareStep => RestartKind == RestartKind.FirmwareSecureBootOn
        ? "Find Secure Boot (often under Boot or Security), set it to Enabled, then save and exit."
        : "Find Secure Boot (often under Boot or Security), set it to Disabled, then save and exit.";
    public bool RestartIsFirmware => RestartKind != RestartKind.Normal;
    public string RestartButton => RestartIsFirmware ? "Restart into Firmware…" : "Restart Now…";

    partial void OnRestartKindChanged(RestartKind value)
    {
        foreach (var p in new[] { nameof(RestartTitle), nameof(RestartBody), nameof(RestartFirmwareStep), nameof(RestartIsFirmware), nameof(RestartButton) })
            OnPropertyChanged(p);
    }

    partial void OnVmsSyncedChanged(bool value) => RefreshFooter();

    /// <summary>Starts a new update for <paramref name="adapter"/>.</summary>
    public async Task StartNewAsync(DisplayAdapter adapter, string? localPackage = null)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _adapter = adapter;
        _localPackage = localPackage;
        GpuName = adapter.FriendlyName;
        IsServer = shell.Snapshot?.Host.IsServerSku ?? true;
        PageIndex = Overview;
        IsBusy = true;
        try
        {
            _check = localPackage is null ? await vendors.CheckAsync(adapter) : null;
            var installed = InstalledVendorVersion.Of(adapter);
            VersionLine = localPackage is not null
                ? $"Installs {System.IO.Path.GetFileName(localPackage)}. Installed now: {(installed.Length > 0 ? installed : adapter.DriverVersion)}."
                : _check!.Latest is null
                    ? $"Installed: {(installed.Length > 0 ? installed : adapter.DriverVersion)}"
                    : _check.UpdateAvailable
                        ? $"{installed} → {_check.Latest.Version}"
                        : $"{(installed.Length > 0 ? installed : adapter.DriverVersion)} is the latest ({_check.Latest.Version}).";
            Unavailable = _check?.Unavailable ?? "";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanStart));
            RefreshFooter();
        }
    }

    /// <summary>Continues an update the app restarted for.</summary>
    public async Task ResumeAsync(OperationRecord op)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _op = op;
        GpuName = op.Request?["friendlyName"]?.GetValue<string>() ?? "GPU";
        IsServer = true;
        updates.Resume(op);
        PageIndex = Progress;
        await RunAsync();
    }

    [RelayCommand]
    private async Task UsePackageAsync()
    {
        if (_adapter is null) return;
        if (await dialogs.PickFileAsync("Driver package", ".exe") is { } p)
            await StartNewAsync(_adapter, p);
    }

    protected override async Task<bool> OnContinueAsync()
    {
        switch (PageIndex)
        {
            case Overview:
                _op = updates.Begin(_adapter!, _localPackage is null ? _check!.Latest : null, _localPackage);
                PageIndex = Progress;
                await RunAsync();
                return false;
            case Machines:
                if (_op is not null) updates.FinishSync(_op);
                ShowDone();
                return false;
            default:
                return true;
        }
    }

    private async Task RunAsync()
    {
        if (_op is null) return;
        IsBusy = true;
        Error = null;
        Notice = "";
        var progress = Ui.Progress<OperationProgress>(_ui, p =>
        {
            ProgressValue = p.Percent;
            ProgressText = p.Text;
            StepItem.Apply(Steps, _op);
        });
        try
        {
            StepItem.Apply(Steps, _op);
            _state = await updates.RunAsync(_op, list => power.EnsureAllOffAsync(list,
                "Restarting the host or installing a GPU driver turns virtual machines off."), progress);
            StepItem.Apply(Steps, _op);
            Notice = _state.Notice ?? "";
            if (_state.Restart is { } kind)
            {
                RestartKind = kind;
                RestartNotice = _state.Notice ?? "";
                PageIndex = Restart;
            }
            else if (_state.VmsToSync.Count > 0)
            {
                VmNames.Clear();
                var snap = await shell.RefreshAsync();
                foreach (var id in _state.VmsToSync)
                    VmNames.Add(snap.Vms.FirstOrDefault(v => v.Id == id)?.Name ?? id.ToString());
                PageIndex = Machines;
            }
            else if (_state.Finished)
                ShowDone();
        }
        catch (Exception ex)
        {
            StepItem.Apply(Steps, _op);
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestartHostAsync()
    {
        if (_op is null) return;
        var what = RestartIsFirmware ? "into the firmware" : "now";
        if (!await dialogs.ConfirmAsync($"Restart {what}?",
                "Save your work in other apps. The PC restarts in 5 seconds; GPU-P VM Manager opens again after you sign in.",
                RestartIsFirmware ? "Restart into Firmware" : "Restart"))
            return;
        IsBusy = true;
        try
        {
            await updates.RestartAsync(_op, RestartKind);
            ProgressText = "Restarting…";
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RetryAsync() => RunAsync();

    [RelayCommand]
    private async Task SyncVmsAsync()
    {
        if (_state is null) return;
        IsBusy = true;
        Error = null;
        var failures = new List<string>();
        try
        {
            var snap = await shell.RefreshAsync();
            foreach (var id in _state.VmsToSync)
            {
                var vm = snap.Vms.FirstOrDefault(v => v.Id == id);
                var gpu = vm?.Gpu is null ? null : snap.Host.FindGpu(vm.Gpu.InstancePath);
                if (vm is null || gpu is null) continue;
                ProgressText = $"Updating {vm.Name}";
                try
                {
                    var r = await sync.SyncAsync(vm, gpu, preferDirect: false, Ui.Progress<OperationProgress>(_ui, p => ProgressText = $"{vm.Name}: {p.Text}"));
                    if (r == SyncOutcome.Declined) failures.Add($"{vm.Name}: skipped");
                }
                catch (Exception ex)
                {
                    failures.Add($"{vm.Name}: {ErrorInfo.From(ex).Title}");
                }
            }
            VmsSynced = true;
            Notice = failures.Count == 0 ? "Every virtual machine has the new driver." : "Not updated: " + string.Join("; ", failures);
            ProgressText = "";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ShowDone()
    {
        var version = _state?.InstalledDriverVersion ?? _op?.Request?["installedVersion"]?.GetValue<string>();
        DoneDetail = $"{GpuName} now runs driver {version}." + (Notice.Length > 0 ? " " + Notice : "");
        PageIndex = Done;
    }
}
