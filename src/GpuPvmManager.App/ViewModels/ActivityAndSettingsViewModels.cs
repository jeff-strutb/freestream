using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Core.Operations;
using GpuPvmManager.Core.Scripting;
using GpuPvmManager.Core.Settings;
using GpuPvmManager.Host;
using GpuPvmManager.Host.Services;
using System.Windows.Threading;

namespace GpuPvmManager.App.ViewModels;

public sealed record StepRow(StepRecord Step)
{
    public string Title => Step.Title;
    public string State => Step.State.ToString();
    public string Time => Step.StartedUtc is { } s
        ? $"{s.LocalDateTime:T}" + (Step.EndedUtc is { } e ? $" – {e.LocalDateTime:T} ({(e - s).TotalSeconds:0.#} s)" : "")
        : "";
    public string Detail => Step.Detail ?? "";
}

public sealed record OperationRow(OperationRecord Op)
{
    public string Title => Op.Title;
    public string Outcome => Op.State switch
    {
        OperationState.Running => "Running or interrupted",
        OperationState.Succeeded => "Succeeded",
        OperationState.Failed => "Failed",
        OperationState.Cancelled => "Cancelled",
        OperationState.RolledBack => "Rolled back",
        OperationState.Abandoned => "Dismissed",
        _ => Op.State.ToString(),
    };
    public string When => $"{Op.StartedUtc.LocalDateTime:g}";
    public string Error => Op.Error ?? "";
    public IReadOnlyList<StepRow> Steps => Op.Steps.Select(s => new StepRow(s)).ToList();
    public string AutomationName => $"{Title}, {Outcome}, {When}";
}

public partial class ActivityViewModel(OperationJournal journal, DiagnosticsService diagnostics, DialogService dialogs) : ObservableObject
{
    private Dispatcher _ui = Dispatcher.CurrentDispatcher;
    public ObservableCollection<OperationRow> Operations { get; } = [];

    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private string _exportText = "";
    [ObservableProperty] private ErrorInfo? _error;

    public void Load()
    {
        _ui = Dispatcher.CurrentDispatcher;
        journal.Changed -= OnChanged;
        journal.Changed += OnChanged;
        Reload();
    }

    public void Unload() => journal.Changed -= OnChanged;

    private void OnChanged(object? sender, EventArgs e) => _ui.InvokeAsync(Reload);

    private void Reload()
    {
        Operations.Clear();
        foreach (var op in journal.History) Operations.Add(new OperationRow(op));
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var path = await dialogs.PickSaveFileAsync($"GpuPvmManager-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}", "Zip archive", ".zip");
        if (path is null) return;
        IsExporting = true;
        Error = null;
        try
        {
            var r = await diagnostics.ExportAsync(path, Ui.Progress<ScriptProgress>(_ui, p => ExportText = p.Text));
            ExportText = $"Saved {r.ZipPath} ({Display.Bytes(r.SizeBytes)})";
        }
        catch (Exception ex)
        {
            Error = ErrorInfo.From(ex);
            ExportText = "";
        }
        finally
        {
            IsExporting = false;
        }
    }
}

public partial class SettingsViewModel(SettingsStore store, DialogService dialogs, AppPaths paths) : ObservableObject
{
    private bool _loading;

    [ObservableProperty] private string _defaultVmFolder = "";
    [ObservableProperty] private string _defaultVhdFolder = "";
    [ObservableProperty] private double _hostMemoryReserveGB = 4;
    [ObservableProperty] private double _defaultVhdSizeGB = 256;
    [ObservableProperty] private double _defaultAllocationPercent = 100;
    [ObservableProperty] private double _shutdownTimeoutSeconds = 120;
    [ObservableProperty] private bool _checkForUpdates = true;

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
    public string DataFolder => paths.Root;

    public void Load()
    {
        _loading = true;
        var s = store.Current;
        DefaultVmFolder = s.DefaultVmFolder;
        DefaultVhdFolder = s.DefaultVhdFolder;
        HostMemoryReserveGB = s.HostMemoryReserveGB;
        DefaultVhdSizeGB = s.DefaultVhdSizeGB;
        DefaultAllocationPercent = s.DefaultAllocationPercent;
        ShutdownTimeoutSeconds = s.ShutdownTimeoutSeconds;
        CheckForUpdates = s.CheckForUpdates;
        _loading = false;
    }

    partial void OnDefaultVmFolderChanged(string value) => Save();
    partial void OnDefaultVhdFolderChanged(string value) => Save();
    partial void OnHostMemoryReserveGBChanged(double value) => Save();
    partial void OnDefaultVhdSizeGBChanged(double value) => Save();
    partial void OnDefaultAllocationPercentChanged(double value) => Save();
    partial void OnShutdownTimeoutSecondsChanged(double value) => Save();
    partial void OnCheckForUpdatesChanged(bool value) => Save();

    private void Save()
    {
        if (_loading) return;
        static int I(double d, int min, int max, int fallback) => double.IsNaN(d) ? fallback : Math.Clamp((int)Math.Round(d), min, max);
        var pct = I(DefaultAllocationPercent, 5, 100, 100);
        pct = pct / 5 * 5;
        store.Update(s => s with
        {
            DefaultVmFolder = DefaultVmFolder.Trim(),
            DefaultVhdFolder = DefaultVhdFolder.Trim(),
            HostMemoryReserveGB = I(HostMemoryReserveGB, 0, 1024, 4),
            DefaultVhdSizeGB = I(DefaultVhdSizeGB, 64, 65536, 256),
            DefaultAllocationPercent = pct,
            ShutdownTimeoutSeconds = I(ShutdownTimeoutSeconds, 10, 3600, 120),
            CheckForUpdates = CheckForUpdates,
        });
    }

    [RelayCommand] private async Task BrowseVmFolderAsync() { if (await dialogs.PickFolderAsync() is { } p) DefaultVmFolder = p; }
    [RelayCommand] private async Task BrowseVhdFolderAsync() { if (await dialogs.PickFolderAsync() is { } p) DefaultVhdFolder = p; }
}
