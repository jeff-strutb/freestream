using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Deploy;
using GpuPvmManager.Core.Rules;
using GpuPvmManager.Core.Validation;
using GpuPvmManager.Host.Dto;
using GpuPvmManager.Host.Services;
using System.Windows.Threading;

namespace GpuPvmManager.App.ViewModels;

public sealed record EditionChoice(EditionDto Edition)
{
    public string Display => $"{Edition.Name} (index {Edition.Index})";
    public override string ToString() => Display;
}

/// <summary>A distribution the app can download, or null for an ISO the user already has.</summary>
public sealed record LinuxChoice(DistroImage? Image)
{
    public string Display => Image?.Name ?? "Use My Own ISO…";
    public override string ToString() => Display;
}

/// <summary>
/// New virtual machine: seven input steps, then one journaled run. Windows and Linux both install with no prompts
/// from a username and password. For Windows the drivers are copied offline before it first starts, so the first
/// boot already has a working GPU; Linux runs its own installer in the VM, which turns off when it's done.
/// </summary>
public partial class NewVmViewModel(
    ShellState shell,
    VmOperations ops,
    ImageDeployService images,
    LinuxDeployService linux,
    VmService vms,
    DialogService dialogs,
    SettingsStore settings) : ObservableObject
{
    public const int StepCount = 7;
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private InventorySnapshot? _snap;
    private OperationFailedException? _failure;
    private LinuxIsoInfo? _linuxIso;
    private bool _catalogLoaded;

    public ObservableCollection<SwitchChoice> Switches { get; } = [];
    public ObservableCollection<GpuChoice> GpuChoices { get; } = [];
    public ObservableCollection<EditionChoice> Editions { get; } = [];
    public ObservableCollection<LinuxChoice> LinuxChoices { get; } = [new LinuxChoice(null)];
    public ObservableCollection<ValidationMessage> Messages { get; } = [];
    public ObservableCollection<string> ReviewLines { get; } = [];

    [ObservableProperty] private int _step = 1;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private ErrorInfo? _error;

    // 1. Name and location
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _folder = "";
    // 2. Processors and memory
    [ObservableProperty] private double _processorCount = 4;
    [ObservableProperty] private double _startupMemoryGB = 8;
    // 3. Storage
    [ObservableProperty] private bool _newDisk = true;
    [ObservableProperty] private double _vhdxSizeGB = 256;
    [ObservableProperty] private string _vhdxFolder = "";
    [ObservableProperty] private string _existingVhdxPath = "";
    // 4. Network
    [ObservableProperty] private SwitchChoice? _selectedSwitch;
    // 5. Operating system
    public IReadOnlyList<string> GuestOsChoices { get; } = ["Windows 11", "Linux"];
    [ObservableProperty] private string _selectedGuestOs = "Windows 11";
    public bool IsLinux => SelectedGuestOs == "Linux";
    [ObservableProperty] private string _isoPath = "";
    [ObservableProperty] private bool _autoDeploy = true;
    [ObservableProperty] private EditionChoice? _selectedEdition;
    [ObservableProperty] private string _adminName = "";
    [ObservableProperty] private string _adminPassword = "";
    [ObservableProperty] private string _adminPasswordConfirm = "";
    [ObservableProperty] private bool _editionsLoading;
    [ObservableProperty] private LinuxChoice? _selectedLinux;
    [ObservableProperty] private bool _catalogLoading;
    [ObservableProperty] private string _linuxIsoStatus = "";
    [ObservableProperty] private bool _linuxDesktop = true;
    // 6. Graphics
    [ObservableProperty] private GpuChoice? _selectedGpu;
    [ObservableProperty] private double _allocationPercent = 100;

    // Run
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isFinished;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _progressIndeterminate = true;
    [ObservableProperty] private string _stepText = "";
    [ObservableProperty] private Guid _createdVmId;
    [ObservableProperty] private bool _isInstalling;

    public string StepHeader => $"Step {Step} of {StepCount}";
    public string StepTitle => Step switch
    {
        1 => "Name and location",
        2 => "Processors and memory",
        3 => "Storage",
        4 => "Network",
        5 => "Operating system",
        6 => "Graphics",
        _ => "Review",
    };
    public bool IsInput => !IsRunning && !IsFinished && !HasFailed;
    public bool CanGoBack => Step > 1 && IsInput;
    public bool IsLastStep => Step == StepCount;
    public bool IsNotLastStep => Step < StepCount;
    public bool Step1 => Step == 1 && IsInput;
    public bool Step2 => Step == 2 && IsInput;
    public bool Step3 => Step == 3 && IsInput;
    public bool Step4 => Step == 4 && IsInput;
    public bool Step5 => Step == 5 && IsInput;
    public bool Step6 => Step == 6 && IsInput;
    public bool Step7 => Step == 7 && IsInput;
    private bool LinuxCanInstallSilently => SelectedLinux?.Image is not null || _linuxIso?.CanInstallSilently == true;
    public bool AutoDeployAvailable => NewDisk && (!IsLinux || LinuxCanInstallSilently);
    public bool ShowCredentials => AutoDeploy && AutoDeployAvailable;
    public bool ShowEditions => ShowCredentials && !IsLinux;
    public bool ShowDesktopChoice => ShowCredentials && IsLinux;
    public bool ShowIsoPicker => !IsLinux || SelectedLinux?.Image is null;
    public string AutoDeployTitle => IsLinux ? "Install Linux automatically" : "Install Windows automatically";
    public string AutoDeployCaption => IsLinux
        ? "No prompts: the virtual machine installs Linux and turns itself off when it's done. Off: the ISO is attached for a manual install."
        : "No prompts: applies Windows to the new disk and copies the GPU driver before the first boot. Off: the ISO is attached for a manual install.";
    public string AccountCaption => IsLinux
        ? "An administrator (sudo) account, created during the install."
        : "An offline local administrator account. No Microsoft account or internet is needed.";
    public double MaxProcessors => _snap?.Host.LogicalProcessors ?? 64;
    public double MaxMemoryGB => _snap is null ? 4 : Math.Floor((_snap.Host.TotalMemoryBytes - Math.Min(_snap.Host.TotalMemoryBytes, settings.Current.HostMemoryReserveBytes)) / (double)ProvenRules.GiB);
    public bool HasGpuSelected => SelectedGpu?.Gpu is not null;

    public string ProcessorCaption
    {
        get
        {
            if (_snap is null) return "";
            var used = _snap.Vms.Where(v => v.IsRunning).Sum(v => v.ProcessorCount);
            return $"{Math.Max(0, _snap.Host.LogicalProcessors - used)} of {_snap.Host.LogicalProcessors} available";
        }
    }

    public string MemoryCaption
    {
        get
        {
            if (_snap is null) return "";
            var reserve = settings.Current.HostMemoryReserveBytes;
            var h = _snap.Host;
            var avail = h.FreeMemoryBytes > reserve ? h.FreeMemoryBytes - reserve : 0;
            var total = h.TotalMemoryBytes > reserve ? h.TotalMemoryBytes - reserve : 0;
            return $"{Display.Bytes(avail)} of {Display.Bytes(total)} available (host reserve {Display.Bytes(reserve)})";
        }
    }

    public string AllocationCaption
    {
        get
        {
            if (SelectedGpu?.Gpu is not { } gpu || _snap is null) return "";
            var committed = ResourceValidator.CommittedByOthers(gpu, _snap.Vms);
            var left = 100 - committed - AllocationPercent;
            return $"Committed now: {committed:0}%. " + (left >= 0
                ? $"Leaves {left:0}% of {gpu.FriendlyName} for other virtual machines."
                : $"{gpu.FriendlyName} would be over-committed by {-left:0}%.");
        }
    }

    public string VhdxPath => NewDisk ? Path.Combine(VhdxFolder, $"{Name}.vhdx") : ExistingVhdxPath;

    public async Task LoadAsync()
    {
        _ui = Dispatcher.CurrentDispatcher;
        IsLoading = true;
        try
        {
            _snap = shell.Snapshot ?? await shell.RefreshAsync();
            var s = settings.Current;
            Folder = string.IsNullOrEmpty(s.DefaultVmFolder) ? _snap.Host.DefaultVmPath : s.DefaultVmFolder;
            VhdxFolder = string.IsNullOrEmpty(s.DefaultVhdFolder) ? _snap.Host.DefaultVhdPath : s.DefaultVhdFolder;
            VhdxSizeGB = s.DefaultVhdSizeGB;
            AllocationPercent = s.DefaultAllocationPercent;
            Switches.Clear();
            Switches.Add(new SwitchChoice(null));
            foreach (var sw in _snap.Host.Switches) Switches.Add(new SwitchChoice(sw.Name));
            SelectedSwitch = Switches.Count > 1 ? Switches[1] : Switches[0];
            GpuChoices.Clear();
            GpuChoices.Add(new GpuChoice(null));
            foreach (var g in _snap.Host.Gpus) GpuChoices.Add(new GpuChoice(g));
            // Default to the first GPU with VRAM (the discrete card), not an iGPU.
            SelectedGpu = GpuChoices.Skip(1).OrderByDescending(c => c.Gpu!.VramBytes).FirstOrDefault() ?? GpuChoices[0];
            ProcessorCount = Math.Min(8, _snap.Host.LogicalProcessors);
            StartupMemoryGB = Math.Clamp(16, 4, Math.Max(4, MaxMemoryGB));
            Notify();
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

    partial void OnStepChanged(int value) { Notify(); if (value == StepCount) BuildReview(); }
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(VhdxPath));
    partial void OnVhdxFolderChanged(string value) => OnPropertyChanged(nameof(VhdxPath));
    partial void OnExistingVhdxPathChanged(string value) => OnPropertyChanged(nameof(VhdxPath));
    partial void OnNewDiskChanged(bool value) { if (!value) AutoDeploy = false; Notify(); OnPropertyChanged(nameof(VhdxPath)); }
    partial void OnAutoDeployChanged(bool value) => Notify();
    partial void OnSelectedGuestOsChanged(string value)
    {
        OnPropertyChanged(nameof(IsLinux));
        Editions.Clear();
        SelectedEdition = null;
        IsoPath = "";
        if (IsLinux) _ = LoadCatalogAsync();
        Notify();
    }
    partial void OnSelectedLinuxChanged(LinuxChoice? value) => Notify();
    partial void OnSelectedGpuChanged(GpuChoice? value) => Notify();
    partial void OnAllocationPercentChanged(double value)
    {
        // The slider moves continuously; allocations are in steps of 5%.
        var snapped = Math.Clamp(Math.Round(value / 5) * 5, 5, 100);
        if (snapped != value) { AllocationPercent = snapped; return; }
        OnPropertyChanged(nameof(AllocationCaption));
    }
    partial void OnIsoPathChanged(string value)
    {
        Editions.Clear();
        SelectedEdition = null;
        _linuxIso = null;
        LinuxIsoStatus = "";
        Notify();
    }
    partial void OnIsRunningChanged(bool value) => Notify();
    partial void OnIsFinishedChanged(bool value) => Notify();
    partial void OnHasFailedChanged(bool value) => Notify();

    private void Notify()
    {
        foreach (var p in new[]
                 {
                     nameof(StepHeader), nameof(StepTitle), nameof(IsInput), nameof(CanGoBack), nameof(IsLastStep), nameof(IsNotLastStep),
                     nameof(Step1), nameof(Step2), nameof(Step3), nameof(Step4), nameof(Step5), nameof(Step6), nameof(Step7),
                     nameof(AutoDeployAvailable), nameof(ShowCredentials), nameof(ShowEditions), nameof(ShowDesktopChoice), nameof(ShowIsoPicker),
                     nameof(AutoDeployTitle), nameof(AutoDeployCaption), nameof(AccountCaption), nameof(IsLinux), nameof(MaxProcessors), nameof(MaxMemoryGB),
                     nameof(ProcessorCaption), nameof(MemoryCaption), nameof(AllocationCaption), nameof(HasGpuSelected),
                 })
            OnPropertyChanged(p);
    }

    /// <summary>Validates the current step. Hard problems block Next; soft ones are shown as warnings.</summary>
    private bool ValidateStep()
    {
        Messages.Clear();
        var hard = new List<string>();
        switch (Step)
        {
            case 1:
                var nameError = ValidateName(Name);
                if (nameError is not null) hard.Add(nameError);
                if (string.IsNullOrWhiteSpace(Folder)) hard.Add("Choose a folder for the virtual machine.");
                break;
            case 2:
            case 6:
                foreach (var m in ValidateResources().Where(m => Step == 2 ? m.Field is Fields.Processors or Fields.Memory : m.Field is Fields.Gpu or Fields.Allocation))
                    Messages.Add(m);
                break;
            case 3:
                if (NewDisk)
                {
                    if (string.IsNullOrWhiteSpace(VhdxFolder)) hard.Add("Choose a folder for the virtual hard disk.");
                    else if (File.Exists(VhdxPath)) hard.Add($"{VhdxPath} already exists.");
                    foreach (var m in ValidateResources().Where(m => m.Field == Fields.Vhdx)) Messages.Add(m);
                }
                else if (!File.Exists(ExistingVhdxPath) || !ExistingVhdxPath.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
                    hard.Add("Choose an existing .vhdx file.");
                break;
            case 5:
                if (IsLinux && SelectedLinux?.Image is null && !string.IsNullOrWhiteSpace(IsoPath) && File.Exists(IsoPath) && _linuxIso is null)
                    hard.Add("Select Check ISO so the app can see which installer it has.");
                else if (ShowCredentials)
                {
                    if (IsLinux)
                    {
                        if (SelectedLinux?.Image is { } image && SelectedSwitch?.Name is null && (image.Id != "ubuntu" || LinuxDesktop))
                            hard.Add($"{image.Name} downloads packages while it installs. Go back and choose a virtual switch.");
                    }
                    else if (!File.Exists(IsoPath)) hard.Add("Choose a Windows 11 ISO image.");
                    else if (SelectedEdition is null) hard.Add("Choose an edition.");
                    var nameProblem = IsLinux ? GuestAccount.ValidateLinuxName(AdminName.Trim()) : GuestAccount.ValidateWindowsName(AdminName.Trim());
                    if (nameProblem is not null) hard.Add(nameProblem);
                    if (string.IsNullOrEmpty(AdminPassword)) hard.Add("Enter a password.");
                    else if (AdminPassword != AdminPasswordConfirm) hard.Add("The passwords don't match.");
                }
                else if (ShowIsoPicker && !string.IsNullOrWhiteSpace(IsoPath) && !File.Exists(IsoPath))
                    hard.Add($"{IsoPath} doesn't exist.");
                break;
        }
        foreach (var h in hard) Messages.Add(new ValidationMessage("Step", Severity.Hard, h));
        return !Messages.Any(m => m.Severity == Severity.Hard);
    }

    private string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Enter a name.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' ') || name.Length > 100)
            return "The name must be valid as a folder name.";
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                             "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (reserved.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase)) return "That name is reserved by Windows.";
        if (_snap?.Vms.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
            return $"A virtual machine named {name} already exists on this host.";
        return null;
    }

    private IReadOnlyList<ValidationMessage> ValidateResources()
    {
        if (_snap is null) return [];
        ulong? free = null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(NewDisk ? VhdxFolder : ExistingVhdxPath));
            if (root is not null) free = (ulong)new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return ResourceValidator.Validate(
            new ResourceRequest((int)ProcessorCount, (ulong)Math.Max(0, StartupMemoryGB) * ProvenRules.GiB,
                NewDisk ? (ulong)Math.Max(0, VhdxSizeGB) * ProvenRules.GiB : null,
                SelectedGpu?.InstancePath, (int)Math.Round(AllocationPercent)),
            new HostSnapshot(_snap.Host, _snap.Vms, settings.Current.HostMemoryReserveBytes, free));
    }

    [RelayCommand]
    private void Next()
    {
        if (!ValidateStep()) return;
        if (Step < StepCount) Step++;
    }

    [RelayCommand]
    private void Back()
    {
        Messages.Clear();
        if (Step > 1) Step--;
    }

    [RelayCommand]
    private async Task LoadEditionsAsync()
    {
        if (!File.Exists(IsoPath)) { Error = new ErrorInfo("Choose an ISO image first", "", "", null, Wpf.Ui.Controls.InfoBarSeverity.Warning); return; }
        EditionsLoading = true;
        Error = null;
        try
        {
            var r = await images.GetEditionsAsync(IsoPath);
            Editions.Clear();
            foreach (var e in r.Editions) Editions.Add(new EditionChoice(e));
            SelectedEdition = Editions.FirstOrDefault(e => e.Edition.Name.EndsWith(" Pro", StringComparison.OrdinalIgnoreCase))
                              ?? Editions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
        finally
        {
            EditionsLoading = false;
        }
    }

    private async Task LoadCatalogAsync()
    {
        if (_catalogLoaded) return;
        CatalogLoading = true;
        try
        {
            var images = await linux.GetCatalogAsync();
            var own = LinuxChoices[^1];
            LinuxChoices.Clear();
            foreach (var i in images) LinuxChoices.Add(new LinuxChoice(i));
            LinuxChoices.Add(own);
            _catalogLoaded = images.Count > 0;
            SelectedLinux ??= LinuxChoices[0];
        }
        finally
        {
            CatalogLoading = false;
        }
    }

    [RelayCommand]
    private async Task CheckIsoAsync()
    {
        if (!File.Exists(IsoPath)) { LinuxIsoStatus = "Choose an ISO image first."; return; }
        try
        {
            _linuxIso = await LinuxDeployService.InspectAsync(IsoPath);
            LinuxIsoStatus = _linuxIso.CanInstallSilently
                ? $"{_linuxIso.Name}: can install automatically."
                : $"{_linuxIso.Name}: {_linuxIso.Reason}";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            _linuxIso = new LinuxIsoInfo(LinuxInstaller.Unsupported, Path.GetFileName(IsoPath), ex.Message);
            LinuxIsoStatus = ex.Message;
        }
        Notify();
    }

    [RelayCommand] private async Task BrowseFolderAsync() { if (await dialogs.PickFolderAsync() is { } p) Folder = p; }
    [RelayCommand] private async Task BrowseVhdxFolderAsync() { if (await dialogs.PickFolderAsync() is { } p) VhdxFolder = p; }
    [RelayCommand] private async Task BrowseExistingVhdxAsync() { if (await dialogs.PickFileAsync("Virtual hard disk", ".vhdx") is { } p) ExistingVhdxPath = p; }
    [RelayCommand] private async Task BrowseIsoAsync() { if (await dialogs.PickFileAsync("Disk image", ".iso") is { } p)
    {
        IsoPath = p;
        if (IsLinux) await CheckIsoAsync();
        else await LoadEditionsAsync();
    } }

    private void BuildReview()
    {
        ReviewLines.Clear();
        void L(string s) => ReviewLines.Add(s);
        var gpu = SelectedGpu?.Gpu;
        L($"Name: {Name}");
        L($"Location: {Path.Combine(Folder, Name)}");
        L(IsLinux
            ? "Linux guest: Generation 2, Secure Boot (Microsoft UEFI Certificate Authority), Trusted Platform Module"
            : "Windows guest: Generation 2, Secure Boot (Microsoft Windows), Trusted Platform Module");
        L("Integration services: Time Synchronization, Data Exchange, Backup (VSS) and Guest Service Interface off; Shutdown and Heartbeat on (R13)");
        L($"Virtual processors: {(int)ProcessorCount}");
        L($"Startup memory: {StartupMemoryGB:0} GB, dynamic memory off");
        L(NewDisk ? $"New dynamically expanding virtual hard disk: {VhdxPath}, {VhdxSizeGB:0} GB" : $"Existing virtual hard disk: {ExistingVhdxPath}");
        L($"Virtual switch: {SelectedSwitch?.Display ?? "Not connected"}");
        var linuxSource = SelectedLinux?.Image is { } download ? $"{download.Name} (downloaded, checksum verified)" : Path.GetFileName(IsoPath);
        if (ShowCredentials && IsLinux)
            L($"Install automatically: {linuxSource}, {(LinuxDesktop ? "with a desktop" : "no desktop")}, administrator account {AdminName.Trim()}. The virtual machine starts now and turns off when it's done");
        else if (ShowCredentials)
            L($"Install automatically: {SelectedEdition?.Display} from {Path.GetFileName(IsoPath)}, offline local account {AdminName.Trim()}; device encryption prevented");
        else if (IsLinux && SelectedLinux?.Image is not null)
            L($"Operating system: install manually from {linuxSource} (DVD first in boot order)");
        else
            L(string.IsNullOrWhiteSpace(IsoPath) ? "Operating system: install later" : $"Operating system: install manually from {Path.GetFileName(IsoPath)} (DVD first in boot order)");
        if (gpu is null)
            L("Graphics: None");
        else
        {
            L($"Graphics: {gpu.FriendlyName}, {AllocationPercent:0}%");
            L($"Rules applied: guest-controlled cache types on, low MMIO 1 GB, high MMIO {Display.Bytes(MmioSizing.HighMmioBytes(gpu.VramBytes))}, automatic stop action Turn off, checkpoints off (R5, R6)");
            L("Partition adapter added by instance path with normalized allocation values (R7, R9, R10)");
            L(IsLinux
                ? "Drivers: after Linux is installed, Set Up GPU in Linux on the virtual machine's page builds dxgkrnl and copies the host driver over SSH"
                : ShowCredentials
                    ? "Host GPU driver copied offline before Windows first starts (R11)"
                    : "Drivers: copy them after Windows is installed and the virtual machine is shut down (R11)");
            if (_snap?.Host is { IsServerSku: true, PolicyCompliant: false })
                L("Windows Server device-assignment policy will be fixed after you confirm; this restarts the Hyper-V Virtual Machine Management service (R1)");
        }
        foreach (var m in ValidateResources().Where(m => m.Severity == Severity.Soft))
            L($"Warning: {m.Message}");
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (_snap is null) return;
        var request = new CreateVmRequest
        {
            Name = Name.Trim(),
            Folder = Folder,
            ProcessorCount = (int)ProcessorCount,
            StartupMemoryBytes = (ulong)StartupMemoryGB * ProvenRules.GiB,
            NewDisk = NewDisk,
            VhdxPath = VhdxPath,
            VhdxSizeBytes = (ulong)VhdxSizeGB * ProvenRules.GiB,
            SwitchName = SelectedSwitch?.Name,
            IsoPath = string.IsNullOrWhiteSpace(IsoPath) ? null : IsoPath,
            AutoDeploy = ShowCredentials && !IsLinux,
            LinuxSilent = ShowCredentials && IsLinux,
            LinuxImage = IsLinux ? SelectedLinux?.Image : null,
            LinuxDesktop = LinuxDesktop,
            TimeZone = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "Etc/UTC",
            GuestOs = IsLinux ? Core.Models.GuestOs.Linux : Core.Models.GuestOs.Windows,
            ImageIndex = SelectedEdition?.Edition.Index ?? 0,
            UiLanguage = SelectedEdition?.Edition.Languages.FirstOrDefault() ?? CultureInfo.CurrentUICulture.Name,
            Locale = CultureInfo.CurrentCulture.Name,
            AdminName = AdminName.Trim(),
            AdminPassword = AdminPassword,
            GpuInstancePath = SelectedGpu?.InstancePath,
            GpuPercent = (int)Math.Round(AllocationPercent),
        };

        IsRunning = true;
        Error = null;
        _failure = null;
        var progress = Ui.Progress<OperationProgress>(_ui, p =>
        {
            ProgressIndeterminate = false;
            ProgressValue = (p.StepNumber - 1 + p.Percent / 100.0) / p.StepCount * 100;
            StepText = $"Step {p.StepNumber} of {p.StepCount}: {p.Text}";
            IsInstalling = request.LinuxSilent && p.StepNumber == p.StepCount - 1;
        });
        try
        {
            CreatedVmId = await ops.CreateAsync(request, _snap, ConfirmPolicyFixAsync, progress);
            ProgressValue = 100;
            StepText = $"{request.Name} is ready.";
            IsFinished = true;
        }
        catch (OperationFailedException ex)
        {
            _failure = ex;
            Error = ErrorInfo.From(ex);
            HasFailed = true;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
            HasFailed = true;
        }
        finally
        {
            // Windows: the password exists only in the answer file. Linux: only its hash, on the seed disc.
            AdminPassword = "";
            AdminPasswordConfirm = "";
            IsRunning = false;
            IsInstalling = false;
        }
    }

    private Task<bool> ConfirmPolicyFixAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        _ui.InvokeAsync(async () =>
        {
            try
            {
                tcs.SetResult(await dialogs.ConfirmAsync("Allow GPU partitioning on this server?",
                    "Windows Server blocks GPU partitioning until RequireSecureDeviceAssignment and RequireSupportedDeviceAssignment are 0. Apply them and restart the Hyper-V Virtual Machine Management service? Running virtual machines aren't affected.",
                    "Allow and Restart Service"));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    [RelayCommand]
    private async Task RemovePartialAsync()
    {
        if (_failure is null) return;
        if (!await dialogs.ConfirmAsync("Remove partially created virtual machine?",
                "Deletes only what this run created: the virtual machine, its new virtual hard disk and the folders the run made.",
                "Remove", destructive: true))
            return;
        try
        {
            await ops.RollBackAsync(_failure.Operation);
            Error = new ErrorInfo("Partially created virtual machine removed", "", "", null, Wpf.Ui.Controls.InfoBarSeverity.Success);
            _failure = null;
            HasFailed = false;
            Step = 1;
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
    }

    [RelayCommand]
    private void EditAgain()
    {
        HasFailed = false;
        Step = StepCount;
    }

    [RelayCommand]
    private async Task StartVmAsync()
    {
        try
        {
            await vms.SetPowerAsync(CreatedVmId, PowerAction.Start);
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
        }
    }

    [RelayCommand]
    private void ConnectVm() => VmService.Connect(Name.Trim());
}
