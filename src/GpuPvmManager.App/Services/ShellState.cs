using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Host.Services;
using System.Windows.Threading;

namespace GpuPvmManager.App.Services;

public enum CreatePhase { Running, Succeeded, Failed }

/// <summary>A New virtual machine run, shown on every page.</summary>
public sealed record CreateStatus(string Name, CreatePhase Phase, string Text, double Percent, Guid VmId = default);

/// <summary>The latest live inventory, shared by pages. Hyper-V stays the source of truth: pages reload on open.</summary>
/// <param name="demo">With <c>--demo</c>: shown instead of reading the host.</param>
public sealed class ShellState(InventoryService inventory, InventorySnapshot? demo = null)
{
    public InventorySnapshot? Snapshot { get; private set; }
    public IReadOnlyList<DriverChange> DriverChanges { get; set; } = [];

    /// <summary>The VM the details page shows (set before navigating to it).</summary>
    public Guid? SelectedVmId { get; set; }

    public event EventHandler<InventorySnapshot>? SnapshotChanged;

    /// <summary>The New virtual machine page with a run in progress or a failure to deal with, so it can be returned to.</summary>
    public object? ActiveNewVmPage { get; set; }

    public event EventHandler<CreateStatus>? CreateStatusChanged;
    public void ReportCreate(CreateStatus status)
    {
        CreatingVmName = status.Phase == CreatePhase.Running ? status.Name : null;
        CreateStatusChanged?.Invoke(this, status);
    }

    /// <summary>The VM still being set up. Its settings stay closed until it's done.</summary>
    public string? CreatingVmName { get; private set; }

    private Task<InventorySnapshot>? _running;
    private bool _runningIncludesDrivers;

    /// <summary>Pages and the shell often ask at the same moment: they share one read, called on the UI thread.</summary>
    public Task<InventorySnapshot> RefreshAsync(bool includeDrivers = true, CancellationToken ct = default)
    {
        if (_running is { IsCompleted: false } && (_runningIncludesDrivers || !includeDrivers)) return _running;
        _runningIncludesDrivers = includeDrivers;
        return _running = ReadAsync(includeDrivers, ct);
    }

    private async Task<InventorySnapshot> ReadAsync(bool includeDrivers, CancellationToken ct)
    {
        var snap = demo ?? await inventory.LoadAsync(includeDrivers, ct);
        Snapshot = snap;
        SnapshotChanged?.Invoke(this, snap);
        return snap;
    }
}

public static class Ui
{
    /// <summary>Progress that marshals onto the UI thread.</summary>
    public static IProgress<T> Progress<T>(Dispatcher dispatcher, Action<T> handler) =>
        new SyncProgress<T>(v => dispatcher.InvokeAsync(() => handler(v)));
}
