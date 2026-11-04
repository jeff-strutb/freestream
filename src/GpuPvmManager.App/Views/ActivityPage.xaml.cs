using System.Windows.Controls;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class ActivityPage : Page, INavigationAware
{
    public ActivityViewModel ViewModel { get; }

    public ActivityPage(ActivityViewModel viewModel)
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

    public Task OnNavigatedFromAsync()
    {
        ViewModel.Unload();
        return Task.CompletedTask;
    }
}
