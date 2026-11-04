using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Host.Services;
using System.Windows.Threading;

namespace GpuPvmManager.App.ViewModels;

public sealed record GpuCapacityRow(PartitionableGpu Gpu, int VmCount)
{
    public string Name => Gpu.FriendlyName;
    public double Committed => Math.Min(100, Gpu.CommittedPercent);
    public bool OverCommitted => Gpu.CommittedPercent > 100.0001;
    public string Summary =>
        $"{Gpu.CommittedPercent:0}% committed across {VmCount} virtual machine{(VmCount == 1 ? "" : "s")}" +
        (Gpu.VramBytes > 0 ? $" · {Display.Bytes(Gpu.VramBytes)} VRAM" : "");
    public string Driver => string.IsNullOrEmpty(Gpu.DriverVersion) ? "Driver: not found" : $"Driver {Gpu.DriverVersion} ({Gpu.DriverDate:yyyy-MM-dd}, {Gpu.InfName})";
    public string Details =>
        $"Instance path: {Gpu.InstancePath}\nPnP ID: {Gpu.PnpId}\nPackage: {Gpu.DriverPackageFolder}\n" +
        $"Partition count: {Gpu.PartitionCount} (valid: {string.Join(", ", Gpu.ValidPartitionCounts)})\n" +
        $"High MMIO needed: {Display.Bytes(MmioSizing.HighMmioBytes(Gpu.VramBytes))}";
}

/// <summary>A host display adapter with its mode (Host only / Partitioned / Dedicated) and driver.</summary>
public sealed record AdapterRow(DisplayAdapter Adapter, GpuMode Mode, int SharedWith)
{
    public string Name => Adapter.FriendlyName;
    public string ModeText => Mode switch
    {
        GpuMode.Dedicated => Adapter.AssignedVmName is { } vm ? $"Dedicated to {vm}" : "Dismounted from the host",
        GpuMode.Partitioned => $"Shared with {SharedWith} virtual machine{(SharedWith == 1 ? "" : "s")}",
        _ => "Used by the host",
    };
    public string DriverText
    {
        get
        {
            if (Adapter.IsDismounted) return "The guest runs its own driver";
            var vendor = GpuPvmManager.Core.Drivers.InstalledVendorVersion.Of(Adapter);
            return vendor.Length > 0 && vendor != Adapter.DriverVersion ? $"Driver {vendor} ({Adapter.DriverVersion})" : $"Driver {Adapter.DriverVersion}";
        }
    }
    public bool CanUpdateDriver => !Adapter.IsDismounted && Adapter.Vendor is GpuVendor.Amd or GpuVendor.Nvidia or GpuVendor.Intel;
    public Wpf.Ui.Controls.SymbolRegular Symbol => Mode == GpuMode.Dedicated ? Wpf.Ui.Controls.SymbolRegular.Desktop24 : Wpf.Ui.Controls.SymbolRegular.Board24;
}

public sealed record SwitchRow(VmSwitchInfo Switch)
{
    public string Name => Switch.Name;
    public string Type => Switch.SwitchType;
}

/// <summary>Host page: processors, memory, switches, GPU capacity and device-assignment policy. Refreshed every 10 s while visible.</summary>
public partial class HostViewModel(ShellState shell, PolicyService policy, DialogService dialogs, SettingsStore settings, WalkthroughLauncher walkthroughs) : ObservableObject
{
    private DispatcherTimer? _timer;
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;

    public ObservableCollection<GpuCapacityRow> Gpus { get; } = [];
    public ObservableCollection<SwitchRow> Switches { get; } = [];
    public ObservableCollection<AdapterRow> Adapters { get; } = [];

    [ObservableProperty] private HostInfo? _host;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private string _processorText = "";
    [ObservableProperty] private string _processorCaption = "";
    [ObservableProperty] private double _memoryUsedPercent;
    [ObservableProperty] private string _memoryText = "";
    [ObservableProperty] private string _memoryCaption = "";
    [ObservableProperty] private string _policyText = "";
    [ObservableProperty] private bool _policyNeedsFix;
    [ObservableProperty] private bool _policyWarning;
    [ObservableProperty] private string _policyWarningText = "";
    [ObservableProperty] private string _stepText = "";

    public string Title => Host is null ? "Host" : $"{Host.ComputerName}";
    public string OsText => Host is null ? "" : $"{Host.OsCaption} (build {Host.Build})";

    public async Task StartAsync()
    {
        _ui = Dispatcher.CurrentDispatcher;
        // Show what's known straight away; the live read replaces it.
        if (shell.Snapshot is { } known) Apply(known);
        await LoadAsync(includeDrivers: shell.Snapshot is null, quiet: shell.Snapshot is not null);
        _timer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += async (_, _) => { if (!IsBusy && !IsLoading) await LoadAsync(includeDrivers: false, quiet: true); };
        _timer.Start();
    }

    public void Stop() => _timer?.Stop();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(includeDrivers: true);

    private async Task LoadAsync(bool includeDrivers, bool quiet = false)
    {
        if (!quiet) IsLoading = true;
        try
        {
            var snap = await shell.RefreshAsync(includeDrivers);
            Apply(snap);
            if (!quiet) Error = null;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Apply(InventorySnapshot snap)
    {
        var h = snap.Host;
        Host = h;
        var runningVp = snap.Vms.Where(v => v.IsRunning).Sum(v => v.ProcessorCount);
        ProcessorText = $"{h.LogicalProcessors} logical processors";
        ProcessorCaption = $"Running virtual machines use {runningVp} virtual processors";

        var used = h.TotalMemoryBytes - Math.Min(h.TotalMemoryBytes, h.FreeMemoryBytes);
        MemoryUsedPercent = h.TotalMemoryBytes == 0 ? 0 : used * 100.0 / h.TotalMemoryBytes;
        MemoryText = $"{Display.Bytes(used)} of {Display.Bytes(h.TotalMemoryBytes)} in use";
        MemoryCaption = $"{Display.Bytes(h.FreeMemoryBytes)} free · host reserve {Display.Bytes(settings.Current.HostMemoryReserveBytes)} · " +
                        $"startup memory of all virtual machines {Display.Bytes(snap.Vms.Aggregate(0UL, (a, v) => a + v.StartupMemoryBytes))}";

        Gpus.Clear();
        foreach (var g in h.Gpus)
            Gpus.Add(new GpuCapacityRow(g, snap.Vms.Count(v => v.Gpu is not null &&
                string.Equals(v.Gpu.InstancePath, g.InstancePath, StringComparison.OrdinalIgnoreCase))));
        Switches.Clear();
        foreach (var s in h.Switches) Switches.Add(new SwitchRow(s));
        Adapters.Clear();
        foreach (var a in h.Adapters)
        {
            var shared = snap.Vms.Count(v => v.Gpu is not null &&
                string.Equals(PnpIdConverter.FromInstancePath(v.Gpu.InstancePath), a.PnpId, StringComparison.OrdinalIgnoreCase));
            Adapters.Add(new AdapterRow(a, Core.Rules.DdaRules.ModeOf(a, snap.Vms), shared));
        }

        if (!h.IsServerSku)
        {
            PolicyText = "Not needed on Windows client editions";
            PolicyNeedsFix = false;
        }
        else
        {
            PolicyText = h.PolicyCompliant
                ? "GPU partitioning allowed (RequireSecureDeviceAssignment = 0, RequireSupportedDeviceAssignment = 0)"
                : $"Blocked: RequireSecureDeviceAssignment = {h.RequireSecureDeviceAssignment?.ToString() ?? "not set"}, RequireSupportedDeviceAssignment = {h.RequireSupportedDeviceAssignment?.ToString() ?? "not set"}";
            PolicyNeedsFix = !h.PolicyCompliant;
        }
        PolicyWarning = h.IsServerSku && (h.PolicyManagedByGpo || policy.WasRevertedByPolicyRefresh(h.PolicyCompliant));
        PolicyWarningText = policy.WasRevertedByPolicyRefresh(h.PolicyCompliant)
            ? "The policy was applied earlier and has been reverted, most likely by a domain Group Policy refresh."
            : h.PolicyManagedByGpo ? "A domain Group Policy manages this key. The next policy refresh can revert the fix; set both values to 0 in the GPO." : "";
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(OsText));
    }

    [RelayCommand]
    private async Task UpdateDriverAsync(AdapterRow? row)
    {
        if (row is null) return;
        _timer?.Stop();
        await walkthroughs.UpdateDriverAsync(row.Adapter);
        _timer?.Start();
        await LoadAsync(includeDrivers: true);
    }

    [RelayCommand]
    private async Task FixPolicyAsync()
    {
        if (!await dialogs.ConfirmAsync("Allow GPU partitioning on this server?",
                "Sets RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment to 0 and restarts the Hyper-V Virtual Machine Management service. Running virtual machines aren't affected.",
                "Allow and Restart Service"))
            return;
        IsBusy = true;
        try
        {
            await policy.ApplyAsync(Ui.Progress<ScriptProgress>(_ui, p => StepText = p.Text));
            StepText = "";
            await LoadAsync(includeDrivers: false);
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
}
