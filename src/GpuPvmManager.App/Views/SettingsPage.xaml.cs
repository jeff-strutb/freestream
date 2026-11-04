using System.Windows.Controls;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class SettingsPage : Page, INavigationAware
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    public Task OnNavigatedToAsync()
    {
        ViewModel.Load();
        return Task.CompletedTask;
    }

    public Task OnNavigatedFromAsync() => Task.CompletedTask;
}
