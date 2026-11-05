using System.Windows;
using System.Windows.Controls;
using GpuPvmManager.App.Services;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class VmDetailsPage : Page, INavigationAware
{
    private readonly ShellState _shell;

    public VmDetailsViewModel ViewModel { get; }

    public VmDetailsPage(VmDetailsViewModel viewModel, ShellState shell)
    {
        ViewModel = viewModel;
        _shell = shell;
        DataContext = viewModel;
        InitializeComponent();
    }

    public async Task OnNavigatedToAsync()
    {
        if (_shell.SelectedVmId is { } id) await ViewModel.LoadAsync(id);
        ViewModel.StartFollowing();
    }

    public Task OnNavigatedFromAsync()
    {
        ViewModel.StopFollowing();
        return Task.CompletedTask;
    }

    private async void FixIssue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: IssueRow row })
            await ViewModel.FixIssueCommand.ExecuteAsync(row);
    }

    private async void ErrorBar_FixRequested(object? sender, ErrorInfo e)
    {
        if (e.FixAction == "ApplyDevicePolicy")
            await ViewModel.ApplyPolicyFixCommand.ExecuteAsync(null);
    }
}
