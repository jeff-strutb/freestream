using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.App.Services;

namespace GpuPvmManager.App.ViewModels;

public partial class VmListViewModel(ShellState shell) : ObservableObject
{
    public ObservableCollection<VmRow> Vms { get; } = [];

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private ErrorInfo? _error;
    [ObservableProperty] private bool _isEmpty;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var snap = await shell.RefreshAsync(includeDrivers: true);
            Vms.Clear();
            foreach (var vm in snap.Vms.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
                Vms.Add(new VmRow(vm, snap.Host));
            IsEmpty = Vms.Count == 0;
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
}
