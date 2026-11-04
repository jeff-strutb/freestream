using GpuPvmManager.Core.Drivers;
using GpuPvmManager.Host.Services;
using System.Windows.Threading;

namespace GpuPvmManager.App.Services;

/// <summary>The latest live inventory, shared by pages. Hyper-V stays the source of truth: pages reload on open.</summary>
public sealed class ShellState(InventoryService inventory)
{
    public InventorySnapshot? Snapshot { get; private set; }
    public IReadOnlyList<DriverChange> DriverChanges { get; set; } = [];

    /// <summary>The VM the details page shows (set before navigating to it).</summary>
    public Guid? SelectedVmId { get; set; }

    public event EventHandler<InventorySnapshot>? SnapshotChanged;

    public async Task<InventorySnapshot> RefreshAsync(bool includeDrivers = true, CancellationToken ct = default)
    {
        var snap = await inventory.LoadAsync(includeDrivers, ct);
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
