using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;
using GpuPvmManager.Host.Services;

namespace GpuPvmManager.App.ViewModels;

public partial class VmListViewModel(ShellState shell) : ObservableObject
{
    public ObservableCollection<VmRow> Vms { get; } = [];

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private bool _isEmpty;

    /// <summary>Opening the page: quick. Refresh also re-reads the host's drivers.</summary>
    public Task OpenAsync() => LoadAsync(includeDrivers: shell.Snapshot is null);

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(includeDrivers: true);

    private async Task LoadAsync(bool includeDrivers)
    {
        // Show what's known straight away; the live read replaces it.
        if (shell.Snapshot is { } known && Vms.Count == 0) Show(known);
        else IsLoading = true;
        Error = null;
        try
        {
            Show(await shell.RefreshAsync(includeDrivers));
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

    private void Show(InventorySnapshot snap)
    {
        Vms.Clear();
        foreach (var vm in snap.Vms.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
            Vms.Add(new VmRow(vm, snap.Host, string.Equals(vm.Name, shell.CreatingVmName, StringComparison.OrdinalIgnoreCase)));
        IsEmpty = Vms.Count == 0;
    }
}
