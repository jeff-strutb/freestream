using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Validation;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.ViewModels.Walkthroughs;

/// <summary>Dedicate a GPU to a VM (DDA). Pages: 0 What changes, 1 Check, 2 Progress, 3 Done (+ guest driver).</summary>
public sealed partial class DedicateGpuViewModel(
    DedicatedGpuService dda,
    LinuxGuestService linux,
    ShellState shell,
    PowerFlow power,
    DriverSyncFlow sync) : WalkthroughViewModel
{
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private VmInfo? _vm;

    public ObservableCollection<DisplayAdapter> Adapters { get; } = [];
    public ObservableCollection<ValidationMessage> Checks { get; } = [];

    [ObservableProperty] private DisplayAdapter? _selected;
    [ObservableProperty] private string _vmName = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private bool _hasBlocker;
    [ObservableProperty] private string _guestResult = "";
    [ObservableProperty] private bool _guestDone;

    public override int PageCount => 4;
    public override string WindowTitle => "Dedicate a GPU";
    public override string RightText => PageIndex switch { 1 => "Dedicate GPU", 3 => "Done", _ => "Continue" };
    public override bool RightEnabled => !IsBusy && (PageIndex != 1 || (Selected is not null && !HasBlocker));
    public override bool RightVisible => PageIndex != 2;
    public override bool LeftVisible => !IsBusy && PageIndex is 0 or 1;
    public bool IsLinux => _vm?.GuestOs == GuestOs.Linux;
    public string GuestDriverText => IsLinux
        ? "Installs the distribution's driver, firmware and Mesa over SSH (NVIDIA: its latest Linux driver)."
        : "Downloads the vendor's latest driver and installs it in the guest over PowerShell Direct.";

    partial void OnSelectedChanged(DisplayAdapter? value) => Recheck();
    partial void OnHasBlockerChanged(bool value) => RefreshFooter();

    public void Load(VmInfo vm)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _vm = vm;
        VmName = vm.Name;
        var snap = shell.Snapshot!;
        Adapters.Clear();
        foreach (var a in snap.Host.Adapters.Where(a => !a.IsDismounted && a.Vendor != GpuVendor.Other))
            Adapters.Add(a);
        Selected = Adapters.OrderByDescending(a => a.VramBytes).FirstOrDefault();
        OnPropertyChanged(nameof(IsLinux));
        OnPropertyChanged(nameof(GuestDriverText));
    }

    private void Recheck()
    {
        Checks.Clear();
        if (Selected is null || _vm is null || shell.Snapshot is null) { HasBlocker = true; return; }
        foreach (var m in DdaRules.CheckAttach(Selected, _vm, shell.Snapshot.Host, shell.Snapshot.Vms)) Checks.Add(m);
        HasBlocker = Checks.Any(c => c.Severity == Severity.Hard);
        RefreshFooter();
    }

    protected override async Task<bool> OnContinueAsync()
    {
        if (PageIndex != 1) return true;
        if (_vm is null || Selected is null) return false;
        var off = await power.EnsureOffAsync(_vm, "dedicate a GPU to it");
        if (off is null) return false;
        PageIndex = 2;
        IsBusy = true;
        Error = null;
        try
        {
            await dda.AttachAsync(_vm with { State = VmState.Off }, Selected, shell.Snapshot!.Host, shell.Snapshot.Vms,
                Ui.Progress<OperationProgress>(_ui, p => { ProgressText = p.Text; ProgressValue = p.Percent; }));
            await shell.RefreshAsync();
            _vm = shell.Snapshot!.Vms.FirstOrDefault(v => v.Id == _vm.Id) ?? _vm;
            PageIndex = 3;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
        }
        return false;
    }

    [RelayCommand]
    private void BackToCheck() => PageIndex = 1;

    [RelayCommand]
    private async Task InstallGuestDriverAsync()
    {
        if (_vm is null || Selected is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var vm = _vm;
            if (vm.GuestOs == GuestOs.Linux)
            {
                if (!await sync.EnsureRunningAsync(vm, "install the GPU driver")) return;
                if (await sync.GetLinuxAddressAsync(vm) is not { } at) return;
                if (sync.GetCredential(vm) is not { } cred) return;
                var r = await linux.SetupDedicatedAsync(vm with { State = VmState.Running }, Selected, at.Address, at.Port, cred,
                    Ui.Progress<OperationProgress>(_ui, p => ProgressText = p.Text));
                GuestResult = r.Message;
            }
            else
            {
                if (!await sync.EnsureRunningAsync(vm, "install the GPU driver")) return;
                if (sync.GetCredential(vm) is not { } cred) return;
                var r = await dda.InstallWindowsGuestDriverAsync(vm with { State = VmState.Running }, Selected, cred, null,
                    Ui.Progress<OperationProgress>(_ui, p => ProgressText = p.Text));
                var dev = r.Devices.FirstOrDefault(d => !d.FriendlyName.Contains("Basic", StringComparison.OrdinalIgnoreCase) &&
                                                        !d.FriendlyName.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase));
                GuestResult = dev is null
                    ? "The driver installed, but the GPU doesn't show in the guest yet. Restart the virtual machine."
                    : $"{dev.FriendlyName}: {dev.Status}, driver {dev.DriverVersion}." + (r.RebootRequired ? " Restart the virtual machine to finish." : "");
            }
            GuestDone = true;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
            ProgressText = "";
        }
    }
}

/// <summary>
/// A partitioned GPU in a Linux guest. Pages: 0 What happens, 1 Connect, 2 Progress, 3 Done.
/// </summary>
public sealed partial class LinuxSetupViewModel(
    LinuxGuestService linux,
    DriverSyncFlow sync,
    ShellState shell,
    GuestProfileStore profiles) : WalkthroughViewModel
{
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private VmInfo? _vm;
    private GuestCredential? _credential;

    public ObservableCollection<StepItem> Steps { get; } = StepItem.From(
    [
        ("connect", "Connect over SSH"), ("packages", "Install build tools and Mesa"), ("dxgkrnl", "Build and load dxgkrnl"),
        ("libraries", "Install the D3D12 libraries"), ("drivers", "Copy the host driver"), ("vulkan", "Build the Vulkan driver"), ("desktop", "Build the desktop's GPU driver"), ("verify", "Check the GPU"),
    ]);

    [ObservableProperty] private string _vmName = "";
    [ObservableProperty] private string _gpuName = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _guestLine = "";
    [ObservableProperty] private bool _connected;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private string _resultTitle = "";
    [ObservableProperty] private string _resultDetail = "";
    [ObservableProperty] private bool _working;

    public override int PageCount => 4;
    public override string WindowTitle => "Set Up the GPU in Linux";
    public override string RightText => PageIndex switch { 1 => "Set Up GPU", 3 => "Done", _ => "Continue" };
    public override bool RightEnabled => !IsBusy && (PageIndex != 1 || Connected);
    public override bool RightVisible => PageIndex != 2;
    public override bool LeftVisible => !IsBusy && PageIndex is 0 or 1;

    partial void OnConnectedChanged(bool value) => RefreshFooter();

    public void Load(VmInfo vm)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _vm = vm;
        VmName = vm.Name;
        GpuName = shell.Snapshot?.Host.FindGpu(vm.Gpu?.InstancePath)?.FriendlyName ?? "GPU";
        Address = profiles.Get(vm.Id).LinuxAddress ?? "";
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (_vm is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            if (!await sync.EnsureRunningAsync(_vm, "set up the GPU")) return;
            _vm = _vm with { State = VmState.Running };
            var at = await sync.GetLinuxAddressAsync(_vm, ask: string.IsNullOrEmpty(Address));
            if (at is null) return;
            Address = at.Value.Port == 22 ? at.Value.Address : $"{at.Value.Address}:{at.Value.Port}";
            _credential = sync.GetCredential(_vm);
            if (_credential is null) return;
            ProgressText = $"Connecting to {Address} over SSH";
            var g = await linux.DetectAsync(at.Value.Address, at.Value.Port, _credential);
            ProgressText = "";
            GuestLine = $"{g.PrettyName}, kernel {g.KernelRelease}";
            Connected = g.Family != LinuxFamily.Unknown;
            if (!Connected) Error = new ErrorInfo($"{g.PrettyName} isn't supported", "The app can only build the GPU drivers on Ubuntu and Debian.", "", null);
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected override async Task<bool> OnContinueAsync()
    {
        if (PageIndex != 1) return true;
        if (_vm is null || _credential is null) return false;
        var gpu = shell.Snapshot?.Host.FindGpu(_vm.Gpu?.InstancePath);
        if (gpu is null || await sync.GetLinuxAddressAsync(_vm) is not { } at) return false;
        PageIndex = 2;
        IsBusy = true;
        Error = null;
        try
        {
            var status = await linux.SetupPartitionedAsync(_vm, gpu, at.Address, at.Port, _credential,
                Ui.Progress<OperationProgress>(_ui, p => { ProgressText = p.Text; StepItem.Apply(Steps, p.Operation!); }));
            Working = status.Working;
            ResultTitle = status.Working ? "The GPU is ready" : "Almost there";
            ResultDetail = status.Message;
            PageIndex = 3;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
        }
        return false;
    }

    [RelayCommand]
    private void BackToConnect() => PageIndex = 1;
}

/// <summary>
/// First-run host setup, shown until the host has what it needs. Pages: 0 Welcome, 1 This host, 2 Done.
/// </summary>
public sealed partial class FirstRunViewModel(
    ShellState shell,
    PolicyService policy,
    VendorDriverService vendors,
    DialogService dialogs,
    SettingsStore settings) : WalkthroughViewModel
{
    public ObservableCollection<HostCheck> Checks { get; } = [];

    [ObservableProperty] private ErrorInfo? _error;

    public override int PageCount => 3;
    public override string WindowTitle => "Welcome";

    /// <summary>Set when the person chose to update a GPU driver from here: the shell opens that walkthrough next.</summary>
    public DisplayAdapter? UpdateDriverFor { get; private set; }

    public async Task LoadAsync()
    {
        Checks.Clear();
        var snap = shell.Snapshot ?? await shell.RefreshAsync();
        var h = snap.Host;
        Checks.Add(new HostCheck("Hyper-V", "The role and the Virtual Machine Management service are running.", true, null));
        if (h.IsServerSku)
            Checks.Add(new HostCheck("GPU partitioning allowed",
                h.PolicyCompliant ? "RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment are 0."
                                  : "Windows Server blocks GPU partitioning until two policy values are 0.",
                h.PolicyCompliant, h.PolicyCompliant ? null : "Allow…"));
        foreach (var a in h.Adapters.Where(a => !a.IsDismounted && a.Vendor is GpuVendor.Amd or GpuVendor.Nvidia))
        {
            var check = await vendors.CheckAsync(a);
            var ok = check.Latest is not null && !check.UpdateAvailable;
            Checks.Add(new HostCheck($"{a.FriendlyName} driver",
                check.Latest is null ? check.Unavailable ?? "The latest version is unknown."
                : check.UpdateAvailable ? $"{check.Installed} is installed; {check.Latest.Version} is available." : $"{check.Installed} is the latest.",
                ok, check.UpdateAvailable ? "Update…" : null) { Adapter = a });
        }
    }

    [RelayCommand]
    private async Task FixAsync(HostCheck? c)
    {
        if (c is null) return;
        Error = null;
        if (c.Adapter is not null)
        {
            UpdateDriverFor = c.Adapter;
            Close();
            return;
        }
        if (!await dialogs.ConfirmAsync("Allow GPU partitioning on this server?",
                "Sets RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment to 0 and restarts the Hyper-V Virtual Machine Management service. Running virtual machines aren't affected.",
                "Allow and Restart Service"))
            return;
        IsBusy = true;
        try
        {
            await policy.ApplyAsync();
            await shell.RefreshAsync(includeDrivers: false);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected override Task<bool> OnContinueAsync()
    {
        if (PageIndex == PageCount - 1) settings.Update(s => s with { FirstRunDone = true });
        return Task.FromResult(true);
    }
}

public sealed record HostCheck(string Title, string Detail, bool Ok, string? FixLabel)
{
    public DisplayAdapter? Adapter { get; init; }
    public bool HasFix => FixLabel is not null;
}
