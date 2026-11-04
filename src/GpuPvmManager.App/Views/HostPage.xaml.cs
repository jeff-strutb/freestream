using System.Windows.Controls;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class HostPage : Page, INavigationAware
{
    public HostViewModel ViewModel { get; }

    public HostPage(HostViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    /// <summary>Refreshes every 10 s while visible.</summary>
    public Task OnNavigatedToAsync() => ViewModel.StartAsync();

    public Task OnNavigatedFromAsync()
    {
        ViewModel.Stop();
        return Task.CompletedTask;
    }
}
