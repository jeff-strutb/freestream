using System.Windows;
using System.Windows.Controls;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class VirtualMachinesPage : Page, INavigationAware
{
    public VmListViewModel ViewModel { get; }

    public VirtualMachinesPage(VmListViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    public Task OnNavigatedToAsync() => ViewModel.RefreshCommand.ExecuteAsync(null);

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    private void New_Click(object sender, RoutedEventArgs e) => App.MainWindow.NavigateTo(typeof(NewVmPage));

    private void Vm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VmRow row }) App.MainWindow.NavigateTo(typeof(VmDetailsPage), row.Id);
    }
}
