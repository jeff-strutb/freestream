using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Core.Models;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Validation;
using GpuPvmManager.Host.PowerShell;
using GpuPvmManager.Host.Services;
using Wpf.Ui.Controls;
using System.Windows.Threading;

namespace GpuPvmManager.App.ViewModels;

/// <summary>
/// VM details: reads the VM's actual state, flags anything that breaks the proven rules, and fixes it.
/// Changes to processors, memory and graphics need the VM Off (R3); Apply handles Shut down / Turn off and
/// restarts the VM only if it was running before.
/// </summary>
public partial class VmDetailsViewModel(
    ShellState shell,
    InventoryService inventory,
    VmOperations ops,
    VmService vms,
    PolicyService policy,
    DriverSyncService drivers,
    DriverSyncFlow syncFlow,
    PowerFlow power,
    DialogService dialogs,
    DiagnosticsService diagnostics,
    SettingsStore settings,
    WalkthroughLauncher walkthroughs,
    GuestProfileStore profiles,
    DedicatedGpuService dda,
    LinuxGuestService linux) : ObservableObject
{
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private Guid _vmId;
    private bool _loadingValues;

    public ObservableCollection<IssueRow> Issues { get; } = [];
    public ObservableCollection<GpuChoice> GpuChoices { get; } = [];
    public ObservableCollection<ValidationMessage> Messages { get; } = [];
    public IReadOnlyList<string> GuestOsChoices { get; } = ["Windows", "Linux"];

    [ObservableProperty] private string _selectedGuestOs = "Windows";
    [ObservableProperty] private string _linuxAddress = "";
    private bool _loadingGuestOs;

    public bool IsLinux => SelectedGuestOs == "Linux";
    public bool IsDedicated => Vm?.Dedicated is not null;
    public string DedicatedText => Vm?.Dedicated is { } d ? d.FriendlyName : "";
    public string DedicatedDetail => Vm?.Dedicated is { } d
        ? $"Dedicated with Discrete Device Assignment. The guest runs the vendor's driver. PCIe location {d.LocationPath}."
        : "";
    public bool CanDedicate => Host?.SupportsDedicatedGpus == true && Vm is { Gpu: null, Dedicated: null };
    public bool CanSetUpLinuxGpu => IsLinux && HasGpu;
    // Recorded when a setup runs to its end, which includes one that reports a problem, so this means "has run", not "works".
    private GuestProfile? LinuxProfile => Vm is null ? null : profiles.Get(Vm.Id);
    public bool LinuxGpuSetUpRan => LinuxProfile?.DxgkrnlBranch is not null;
    public string LinuxGpuSetupTitle => LinuxGpuSetUpRan ? "GPU setup has run in Linux" : "Set up the GPU in Linux";
    public string LinuxGpuSetupDetail => LinuxProfile is { DxgkrnlBranch: { } branch } p
        ? $"dxgkrnl from {branch}, WSL {p.WslVersion}. Run it again if a step failed or the GPU stops working."
        : "Builds dxgkrnl and the Vulkan and desktop GPU drivers, installs the D3D12 libraries and Mesa, and copies the host driver, over SSH.";
    public bool ShowPartitionControls => !IsDedicated;

    partial void OnSelectedGuestOsChanged(string value)
    {
        if (!_loadingGuestOs && Vm is not null)
            profiles.Update(Vm.Id, p => p with { GuestOs = value == "Linux" ? GuestOs.Linux : GuestOs.Windows });
        OnPropertyChanged(nameof(IsLinux));
        OnPropertyChanged(nameof(CanSetUpLinuxGpu));
    }

    [ObservableProperty] private VmInfo? _vm;
    [ObservableProperty] private HostInfo? _host;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _progressIndeterminate = true;
    [ObservableProperty] private string _stepText = "";
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private string? _notice;

    // Editable values.
    [ObservableProperty] private double _processorCount;
    [ObservableProperty] private double _startupMemoryGB;
    [ObservableProperty] private GpuChoice? _selectedGpu;
    [ObservableProperty] private double _allocationPercent = 100;

    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _hasHardError;

    public string Name => Vm?.Name ?? "";
    public string StateText => Vm is null ? "" : Display.State(Vm.State);
    public SymbolRegular StateSymbol => Vm is null ? SymbolRegular.Desktop24 : Display.StateSymbol(Vm.State);
    public bool IsOff => Vm?.IsOff ?? false;
    public bool IsRunning => Vm?.IsRunning ?? false;
    public bool CanStart => Vm is { State: VmState.Off or VmState.Saved or VmState.Paused };
    public bool CanStop => Vm is { State: VmState.Running or VmState.Paused };
    public bool ShowTurnOffToApply => IsDirty && !IsOff;
    public bool HasIssues => Issues.Count > 0;
    public bool HasNotice => !string.IsNullOrEmpty(Notice);
    public bool HasGpu => Vm?.Gpu is not null;
    public bool HasGpuSelected => SelectedGpu?.Gpu is not null;

    // Never below the VM's own value: a NumberBox clamps to its maximum and writes that back into the edit.
    public double MaxProcessors => Math.Max(Host?.LogicalProcessors ?? 2, Vm?.ProcessorCount ?? 2);
    public double MaxMemoryGB => Math.Max(
        Host is null ? 4 : Math.Floor((Host.TotalMemoryBytes - Math.Min(Host.TotalMemoryBytes, settings.Current.HostMemoryReserveBytes)) / (double)ProvenRules.GiB),
        Vm is null ? 4 : Math.Ceiling(Vm.StartupMemoryBytes / (double)ProvenRules.GiB));

    public string ProcessorCaption
    {
        get
        {
            if (Host is null || Snapshot is null) return "";
            var used = Snapshot.Vms.Where(v => v.IsRunning && v.Id != _vmId).Sum(v => v.ProcessorCount);
            return $"{Math.Max(0, Host.LogicalProcessors - used)} of {Host.LogicalProcessors} available";
        }
    }

    public string MemoryCaption
    {
        get
        {
            if (Host is null) return "";
            var reserve = settings.Current.HostMemoryReserveBytes;
            var free = Host.FreeMemoryBytes + (Vm is { IsRunning: true } ? Vm.AssignedMemoryBytes : 0);
            var avail = free > reserve ? free - reserve : 0;
            var total = Host.TotalMemoryBytes > reserve ? Host.TotalMemoryBytes - reserve : 0;
            return $"{Display.Bytes(avail)} of {Display.Bytes(total)} available (host reserve {Display.Bytes(reserve)})";
        }
    }

    public string AllocationCaption
    {
        get
        {
            var gpu = SelectedGpu?.Gpu;
            if (gpu is null || Snapshot is null) return "";
            var others = ResourceValidator.CommittedByOthers(gpu, Snapshot.Vms.Where(v => v.Id != _vmId));
            var left = 100 - others - AllocationPercent;
            return left >= 0
                ? $"Leaves {left:0}% of {gpu.FriendlyName} for other virtual machines"
                : $"{gpu.FriendlyName} would be over-committed by {-left:0}%";
        }
    }

    public string DriverStatusText => Vm is null ? "" : Display.Driver(Vm.DriverStatus);
    public string DriverDetail
    {
        get
        {
            if (Vm?.Manifest is not { } m) return "";
            return $"{m.FriendlyName} driver {m.DriverVersion} ({m.DriverDate}), synced {m.SyncedUtc.LocalDateTime:g} ({m.Method})";
        }
    }
    public bool CanCopyDrivers => HasGpu && Vm!.DriverStatus is not DriverSyncStatus.NotApplicable;
    public bool CanSyncWhileRunning => HasGpu && IsRunning;
    public string CopyDriversLabel => (Vm?.DriverStatus is DriverSyncStatus.NeverSynced or DriverSyncStatus.WaitingForWindowsInstallation)
        ? "Copy Drivers" : "Sync Drivers";

    public string GpuDetails
    {
        get
        {
            if (Vm?.Gpu is not { } g) return "";
            var v = g.Values;
            return $"Instance path: {g.InstancePath}\n" +
                   $"VRAM min/max/optimal: {v.MinVram} / {v.MaxVram} / {v.OptimalVram}\n" +
                   $"Encode min/max/optimal: {v.MinEncode} / {v.MaxEncode} / {v.OptimalEncode}\n" +
                   $"Decode min/max/optimal: {v.MinDecode} / {v.MaxDecode} / {v.OptimalDecode}\n" +
                   $"Compute min/max/optimal: {v.MinCompute} / {v.MaxCompute} / {v.OptimalCompute}";
        }
    }

    public string AdvancedSummary => Vm is null ? "" :
        $"Generation {Vm.Generation}, configuration version {Vm.Version}\n" +
        $"Low MMIO space: {Display.Bytes(Vm.LowMmioBytes)}; high MMIO space: {Display.Bytes(Vm.HighMmioBytes)}\n" +
        $"Guest-controlled cache types: {(Vm.GuestControlledCacheTypes ? "On" : "Off")}\n" +
        $"Automatic stop action: {Vm.AutomaticStopAction}; checkpoints: {Vm.CheckpointType}\n" +
        $"Secure Boot: {(Vm.SecureBootEnabled ? "On" : "Off")}; Trusted Platform Module: {(Vm.TpmEnabled ? "On" : "Off")}\n" +
        $"Integration services: {(Vm.IntegrationServices.Count == 0 ? "unknown" : string.Join(", ", Vm.IntegrationServices.Select(s => $"{s.Name} {(s.Enabled ? "on" : "off")}")))}\n" +
        $"Virtual hard disk: {Vm.DiskPath ?? "none"}";

    private InventorySnapshot? Snapshot { get; set; }

    /// <summary>Follows Hyper-V while the page is open, so its state doesn't go stale.</summary>
    public void StartFollowing()
    {
        _follow ??= new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, async (_, _) => await FollowAsync(), _ui);
        _follow.Start();
    }

    public void StopFollowing() => _follow?.Stop();

    private async Task FollowAsync()
    {
        if (_following || IsBusy || IsLoading || Vm is null || Host is null) return;
        _following = true;
        try
        {
            var fresh = await inventory.LoadVmAsync(_vmId, Host, readGuest: false);
            if (IsBusy || IsLoading || Vm?.Id != fresh.Id) return;
            Vm = fresh;
            if (!Issues.Select(i => i.Issue).SequenceEqual(fresh.Issues))
            {
                Issues.Clear();
                foreach (var i in fresh.Issues) Issues.Add(new IssueRow(i));
            }
            NotifyAll();
        }
        catch (Exception ex) when (ex is ScriptFailedException or InvalidOperationException)
        {
            // The next tick tries again; a real problem shows on Refresh.
        }
        finally
        {
            _following = false;
        }
    }

    private DispatcherTimer? _follow;
    private bool _following;

    public async Task LoadAsync(Guid vmId)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _vmId = vmId;
        Error = null;
        // Show what's known straight away; the live read replaces it.
        var cached = shell.Snapshot?.Vms.FirstOrDefault(v => v.Id == vmId);
        if (cached is not null)
        {
            Snapshot = shell.Snapshot;
            Host = Snapshot!.Host;
            Vm = cached;
            ResetEdits();
        }
        else IsLoading = true;
        try
        {
            var snap = await shell.RefreshAsync(includeDrivers: shell.Snapshot is null);
            Snapshot = snap;
            Host = snap.Host;
            var listed = snap.Vms.FirstOrDefault(v => v.Id == vmId) ?? throw new InvalidOperationException("The virtual machine no longer exists.");
            // Off VM: confirm driver status from the guest manifest (read-only mount).
            Vm = await inventory.LoadVmAsync(vmId, snap.Host, readGuest: listed.IsOff && listed.Gpu is not null);
            // Keep anything typed while the live read ran.
            if (cached is null || !IsDirty) ResetEdits();
            else NotifyAll();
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

    private void ResetEdits()
    {
        if (Vm is null || Host is null) return;
        _loadingValues = true;
        // Before the values: a stale maximum would clamp them.
        OnPropertyChanged(nameof(MaxProcessors));
        OnPropertyChanged(nameof(MaxMemoryGB));
        ProcessorCount = Vm.ProcessorCount;
        StartupMemoryGB = Math.Round(Vm.StartupMemoryBytes / (double)ProvenRules.GiB);
        GpuChoices.Clear();
        GpuChoices.Add(new GpuChoice(null));
        foreach (var g in Host.Gpus) GpuChoices.Add(new GpuChoice(g));
        SelectedGpu = GpuChoices.FirstOrDefault(c => c.InstancePath is not null &&
                                                     string.Equals(c.InstancePath, Vm.Gpu?.InstancePath, StringComparison.OrdinalIgnoreCase))
                      ?? GpuChoices[0];
        AllocationPercent = Vm.Gpu is { AllocationPercent: > 0 } a ? a.AllocationPercent : settings.Current.DefaultAllocationPercent;
        Issues.Clear();
        foreach (var i in Vm.Issues) Issues.Add(new IssueRow(i));
        _loadingGuestOs = true;
        SelectedGuestOs = Vm.GuestOs == GuestOs.Linux ? "Linux" : "Windows";
        _loadingGuestOs = false;
        LinuxAddress = profiles.Get(Vm.Id).LinuxAddress ?? "";
        _loadingValues = false;
        Revalidate();
        NotifyAll();
    }

    public string IssuesTitle => Issues.Count == 1 ? "1 issue on this virtual machine" : $"{Issues.Count} issues on this virtual machine";

    private void NotifyAll()
    {
        foreach (var p in new[]
                 {
                     nameof(Name), nameof(StateText), nameof(StateSymbol), nameof(IsOff), nameof(IsRunning), nameof(CanStart),
                     nameof(CanStop), nameof(HasIssues), nameof(IssuesTitle), nameof(HasGpu), nameof(MaxProcessors), nameof(MaxMemoryGB),
                     nameof(ProcessorCaption), nameof(MemoryCaption), nameof(AllocationCaption), nameof(DriverStatusText),
                     nameof(DriverDetail), nameof(CanCopyDrivers), nameof(CanSyncWhileRunning), nameof(CopyDriversLabel),
                     nameof(GpuDetails), nameof(AdvancedSummary), nameof(ShowTurnOffToApply),
                     nameof(IsLinux), nameof(IsDedicated), nameof(DedicatedText), nameof(DedicatedDetail), nameof(CanDedicate),
                     nameof(CanSetUpLinuxGpu), nameof(LinuxGpuSetUpRan), nameof(LinuxGpuSetupTitle), nameof(LinuxGpuSetupDetail),
                     nameof(ShowPartitionControls),
                 })
            OnPropertyChanged(p);
    }

    partial void OnProcessorCountChanged(double value) => Revalidate();
    partial void OnStartupMemoryGBChanged(double value) => Revalidate();
    partial void OnSelectedGpuChanged(GpuChoice? value) { Revalidate(); OnPropertyChanged(nameof(AllocationCaption)); OnPropertyChanged(nameof(HasGpuSelected)); }
    partial void OnAllocationPercentChanged(double value)
    {
        var snapped = Math.Clamp(Math.Round(value / 5) * 5, 5, 100);
        if (snapped != value) { AllocationPercent = snapped; return; }
        Revalidate();
        OnPropertyChanged(nameof(AllocationCaption));
    }
    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(ShowTurnOffToApply));
    partial void OnNoticeChanged(string? value) => OnPropertyChanged(nameof(HasNotice));

    private void Revalidate()
    {
        if (_loadingValues || Vm is null || Host is null || Snapshot is null) return;
        var vp = double.IsNaN(ProcessorCount) ? 0 : (int)ProcessorCount;
        var mem = double.IsNaN(StartupMemoryGB) ? 0 : (ulong)Math.Max(0, StartupMemoryGB) * ProvenRules.GiB;
        var pct = (int)Math.Round(AllocationPercent);
        var msgs = ResourceValidator.Validate(new ResourceRequest(vp, mem, null, SelectedGpu?.InstancePath, pct),
            new HostSnapshot(Host, Snapshot.Vms, settings.Current.HostMemoryReserveBytes), Vm.Id);
        Messages.Clear();
        foreach (var m in msgs) Messages.Add(m);
        HasHardError = ResourceValidator.HasHard(msgs);

        IsDirty = vp != Vm.ProcessorCount
                  || mem != Vm.StartupMemoryBytes
                  || !string.Equals(SelectedGpu?.InstancePath, Vm.Gpu?.InstancePath, StringComparison.OrdinalIgnoreCase)
                  || (Vm.Gpu is not null && SelectedGpu?.Gpu is not null && pct != Vm.Gpu.AllocationPercent);
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private bool CanApply() => IsDirty && !HasHardError && !IsBusy;

    [RelayCommand]
    private void Discard() => ResetEdits();

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (Vm is null || Snapshot is null) return;
        var vm = Vm;
        var vp = (int)ProcessorCount;
        var mem = (ulong)StartupMemoryGB * ProvenRules.GiB;
        var pct = (int)Math.Round(AllocationPercent);
        var target = SelectedGpu?.Gpu;

        var change = new VmChangeRequest
        {
            ProcessorCount = vp != vm.ProcessorCount ? vp : null,
            StartupMemoryBytes = mem != vm.StartupMemoryBytes ? mem : null,
            GpuPercent = pct,
        };
        if (vm.Gpu is null && target is not null)
            change = change with { GpuChange = GpuChangeKind.Add, GpuInstancePath = target.InstancePath };
        else if (vm.Gpu is not null && target is null)
        {
            var removeFiles = await ConfirmRemoveGpuAsync(vm);
            if (removeFiles is null) return;
            change = change with { GpuChange = GpuChangeKind.Remove, RemoveDriverFilesWithGpu = removeFiles.Value };
        }
        else if (vm.Gpu is not null && target is not null &&
                 !string.Equals(vm.Gpu.InstancePath, target.InstancePath, StringComparison.OrdinalIgnoreCase))
        {
            if (!await dialogs.ConfirmAsync($"Switch {vm.Name} to {target.FriendlyName}?",
                    "The partition adapter is replaced, High MMIO space is rechecked, and the drivers are synced from the new GPU. Driver files from the previous GPU that the app copied are removed.",
                    "Switch GPU"))
                return;
            change = change with { GpuChange = GpuChangeKind.SwitchGpu, GpuInstancePath = target.InstancePath };
        }
        else if (vm.Gpu is not null && target is not null && pct != vm.Gpu.AllocationPercent)
            change = change with { GpuChange = GpuChangeKind.SetAllocation, GpuInstancePath = target.InstancePath };

        await RunChangeAsync(vm, change);
    }

    private async Task<bool?> ConfirmRemoveGpuAsync(VmInfo vm)
    {
        if (!await dialogs.ConfirmAsync($"Remove the GPU from {vm.Name}?",
                "The GPU partition adapter is removed. The virtual machine keeps running without GPU acceleration.", "Remove GPU", destructive: true))
            return null;
        if (vm.Manifest is null || vm.Manifest.Method == ManifestMethods.External) return false;
        return await dialogs.ConfirmAsync("Remove the copied driver files too?",
            "The host driver files the app copied into the guest are deleted offline. Files the app didn't copy are left alone.",
            "Remove Driver Files", "Keep Them");
    }

    [RelayCommand]
    private async Task RemoveGpuAsync()
    {
        if (Vm?.Gpu is null) return;
        var removeFiles = await ConfirmRemoveGpuAsync(Vm);
        if (removeFiles is null) return;
        await RunChangeAsync(Vm, new VmChangeRequest { GpuChange = GpuChangeKind.Remove, RemoveDriverFilesWithGpu = removeFiles.Value });
    }

    private async Task RunChangeAsync(VmInfo vm, VmChangeRequest change)
    {
        await RunBusyAsync(async progress =>
        {
            var wasRunning = await power.EnsureOffAsync(vm);
            if (wasRunning is null) return;
            await ops.ApplyChangesAsync(vm with { State = VmState.Off }, Snapshot!, change, progress);
            await power.RestartIfWasRunningAsync(vm.Id, wasRunning.Value);
            Notice = wasRunning.Value ? $"Changes applied and {vm.Name} restarted." : "Changes applied.";
        });
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private async Task FixIssueAsync(IssueRow? row)
    {
        if (row is null || Vm is null || Host is null) return;
        var vm = Vm;
        switch (row.Issue.Kind)
        {
            case var k when ComplianceChecker.IsSettingsIssue(k):
                await RunChangeAsync(vm, new VmChangeRequest { FixSettings = true });
                break;
            case ComplianceIssueKind.GpuAllocationUnset when vm.Gpu is not null:
                await RunChangeAsync(vm, new VmChangeRequest
                {
                    GpuChange = GpuChangeKind.SetAllocation,
                    GpuInstancePath = vm.Gpu.InstancePath,
                    GpuPercent = settings.Current.DefaultAllocationPercent,
                });
                break;
            case ComplianceIssueKind.DevicePolicy:
                await ApplyPolicyFixAsync();
                break;
            // A guest that's never been set up needs everything, not just the driver files.
            case ComplianceIssueKind.DriverSync when vm.GuestOs == GuestOs.Linux && profiles.Get(vm.Id).DxgkrnlBranch is null:
                await SetUpLinuxGpuAsync();
                break;
            case ComplianceIssueKind.DriverSync:
                await SyncDriversCoreAsync(preferDirect: vm.DriverStatus == DriverSyncStatus.CantRead && vm.IsRunning);
                break;
        }
    }

    [RelayCommand]
    private async Task FixAllSettingsAsync()
    {
        if (Vm is null) return;
        await RunChangeAsync(Vm, new VmChangeRequest { FixSettings = true });
    }

    [RelayCommand]
    private async Task ApplyPolicyFixAsync()
    {
        if (!await dialogs.ConfirmAsync("Allow GPU partitioning on this server?",
                "Sets RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment to 0 and restarts the Hyper-V Virtual Machine Management service. Running virtual machines aren't affected.",
                "Allow and Restart Service"))
            return;
        await RunBusyAsync(async progress =>
        {
            await policy.ApplyAsync(new SyncProgress<GpuPvmManager.Core.Scripting.ScriptProgress>(p =>
                progress.Report(new OperationProgress(null, "policy", 1, 1, p.Percent, p.Text))));
            Notice = "Device-assignment policy applied.";
        });
        await LoadAsync(_vmId);
    }

    [RelayCommand]
    private Task SyncDriversAsync() => SyncDriversCoreAsync(preferDirect: false);

    [RelayCommand]
    private Task SyncWhileRunningAsync() => SyncDriversCoreAsync(preferDirect: true);

    private async Task SyncDriversCoreAsync(bool preferDirect)
    {
        if (Vm?.Gpu is null || Host is null) return;
        var gpu = Host.FindGpu(Vm.Gpu.InstancePath);
        if (gpu is null)
        {
            Error = new ErrorInfo("The assigned GPU isn't on this host", "Choose a GPU under Graphics first.", "", null);
            return;
        }
        var vm = Vm;
        await RunBusyAsync(async progress =>
        {
            var outcome = await syncFlow.SyncAsync(vm, gpu, preferDirect, progress);
            Notice = outcome switch
            {
                SyncOutcome.Synced => "Drivers are up to date.",
                SyncOutcome.SyncedRestartNeeded => $"Drivers copied. Restart {vm.Name} to finish.",
                _ => null,
            };
        });
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private async Task VerifyGpuAsync()
    {
        if (Vm is { GuestOs: GuestOs.Linux } lv && (lv.Gpu is not null || lv.Dedicated is not null))
        {
            if (await syncFlow.GetLinuxAddressAsync(lv) is not { } at || syncFlow.GetCredential(lv) is not { } lc) return;
            await RunBusyAsync(async _ =>
            {
                var r = await linux.VerifyAsync(lv, at.Address, at.Port, lc);
                if (r.Working) Notice = r.Message;
                else Error = new ErrorInfo(r.Message, "", r.Detail, null, Wpf.Ui.Controls.InfoBarSeverity.Warning);
            });
            return;
        }
        if (Vm?.Gpu is null || Host?.FindGpu(Vm.Gpu.InstancePath) is not { } gpu) return;
        var vm = Vm;
        var cred = syncFlow.GetCredential(vm);
        if (cred is null) return;
        await RunBusyAsync(async _ =>
        {
            var r = await drivers.VerifyAsync(vm.Id, gpu, cred);
            if (r.State == GuestGpuState.Working)
                Notice = $"GPU working: {gpu.FriendlyName} with driver {r.Device!.DriverVersion}.";
            else
                Error = new ErrorInfo(r.Message, "Sync drivers, then restart the virtual machine.", r.Device?.InstanceId ?? "", null, Wpf.Ui.Controls.InfoBarSeverity.Warning);
        });
    }

    [RelayCommand]
    private async Task GatherGuestDiagnosticsAsync()
    {
        if (Vm is not { } vm || await syncFlow.GetLinuxAddressAsync(vm) is not { } at || syncFlow.GetCredential(vm) is not { } credential) return;
        await RunBusyAsync(async _ =>
        {
            var path = await linux.GatherDiagnosticsAsync(vm, at.Address, at.Port, credential);
            Notice = $"Saved {path}. Export Diagnostics on the Activity page includes it.";
        });
    }

    [RelayCommand]
    private async Task DedicateGpuAsync()
    {
        if (Vm is null) return;
        walkthroughs.DedicateGpu(Vm);
        await LoadAsync(Vm.Id);
    }

    [RelayCommand]
    private async Task ReturnGpuAsync()
    {
        if (Vm?.Dedicated is not { } d) return;
        var vm = Vm;
        if (!await dialogs.ConfirmAsync($"Return {d.FriendlyName} to the host?",
                $"{vm.Name} loses the GPU, and the host can use it again. {vm.Name} is shut down first if it's running.",
                "Return GPU", destructive: true))
            return;
        await RunBusyAsync(async progress =>
        {
            var wasRunning = await power.EnsureOffAsync(vm, "return its GPU");
            if (wasRunning is null) return;
            await dda.DetachAsync(vm with { State = VmState.Off }, progress);
            Notice = $"{d.FriendlyName} is back on the host.";
        });
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private async Task InstallGuestDriverAsync()
    {
        if (Vm?.Dedicated is not { } d || Host is null) return;
        var vm = Vm;
        var adapter = Host.FindAdapter(d.LocationPath) ?? new DisplayAdapter(d.InstanceId, d.LocationPath, d.FriendlyName, "", "", false, true, vm.Id, vm.Name);
        if (!await syncFlow.EnsureRunningAsync(vm, "install the GPU driver")) return;
        await RunBusyAsync(async progress =>
        {
            if (vm.GuestOs == GuestOs.Linux)
            {
                if (await syncFlow.GetLinuxAddressAsync(vm) is not { } at || syncFlow.GetCredential(vm) is not { } lc) return;
                var r = await linux.SetupDedicatedAsync(vm with { State = VmState.Running }, adapter, at.Address, at.Port, lc, progress);
                Notice = r.Message;
            }
            else
            {
                if (syncFlow.GetCredential(vm) is not { } cred) return;
                var r = await dda.InstallWindowsGuestDriverAsync(vm with { State = VmState.Running }, adapter, cred, null, progress);
                Notice = r.RebootRequired ? "Driver installed. Restart the virtual machine to finish." : "Driver installed.";
            }
        });
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private async Task SetUpLinuxGpuAsync()
    {
        if (Vm is null) return;
        walkthroughs.LinuxSetup(Vm);
        await LoadAsync(Vm.Id);
    }

    [RelayCommand]
    private async Task ChangeLinuxAddressAsync()
    {
        if (Vm is null) return;
        if (await syncFlow.GetLinuxAddressAsync(Vm, ask: true) is { } at)
            LinuxAddress = at.Port == 22 ? at.Address : $"{at.Address}:{at.Port}";
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (Vm is null) return;
        var id = Vm.Id;
        var started = DateTimeOffset.UtcNow;
        await RunBusyAsync(async _ =>
        {
            try
            {
                await vms.SetPowerAsync(id, PowerAction.Start);
            }
            catch (Exception ex)
            {
                // A failed start's message is rarely the cause: read the Hyper-V logs and translate.
                var t = await diagnostics.ExplainAsync(ex, started, id, Vm?.Name);
                Error = ErrorInfo.From(t, ex);
            }
        }, catchErrors: false);
        await LoadAsync(id);
    }

    [RelayCommand]
    private async Task ShutDownAsync()
    {
        if (Vm is null) return;
        var vm = Vm;
        if (!await dialogs.ConfirmAsync($"Shut down {vm.Name}?", "The guest operating system is asked to shut down.", "Shut Down")) return;
        await RunBusyAsync(async _ =>
        {
            var r = await vms.SetPowerAsync(vm.Id, PowerAction.Shutdown);
            if (!r.Completed) Error = new ErrorInfo($"{vm.Name} didn't shut down", r.Reason ?? "", "", null, Wpf.Ui.Controls.InfoBarSeverity.Warning);
        });
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private async Task TurnOffAsync()
    {
        if (Vm is null) return;
        var vm = Vm;
        if (!await dialogs.ConfirmAsync($"Turn off {vm.Name}?", "Turning off is like pulling the power cord. Unsaved work in the guest is lost.", "Turn Off", destructive: true)) return;
        await RunBusyAsync(async _ => await vms.SetPowerAsync(vm.Id, PowerAction.TurnOff));
        await LoadAsync(vm.Id);
    }

    [RelayCommand]
    private void Connect()
    {
        if (Vm is not null) VmService.Connect(Vm.Name);
    }

    private async Task RunBusyAsync(Func<IProgress<OperationProgress>, Task> work, bool catchErrors = true)
    {
        IsBusy = true;
        Error = null;
        Notice = null;
        ProgressIndeterminate = true;
        StepText = "Working";
        ApplyCommand.NotifyCanExecuteChanged();
        var progress = Ui.Progress<OperationProgress>(_ui, p =>
        {
            ProgressIndeterminate = false;
            ProgressValue = p.Percent;
            StepText = p.StepCount > 1 ? $"Step {p.StepNumber} of {p.StepCount}: {p.Text}" : p.Text;
        });
        try
        {
            await work(progress);
        }
        catch (Exception ex) when (catchErrors)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            IsBusy = false;
            ApplyCommand.NotifyCanExecuteChanged();
        }
    }
}
