using System.Windows.Controls;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class OsLibraryPage : Page, INavigationAware
{
    public OsLibraryViewModel ViewModel { get; }

    public OsLibraryPage(OsLibraryViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    public Task OnNavigatedToAsync() => ViewModel.LoadAsync();

    public Task OnNavigatedFromAsync() => Task.CompletedTask;
}
