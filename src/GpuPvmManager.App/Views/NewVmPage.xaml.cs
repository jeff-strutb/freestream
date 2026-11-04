using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using GpuPvmManager.App.Services;
using GpuPvmManager.App.ViewModels;
using Wpf.Ui.Abstractions.Controls;

namespace GpuPvmManager.App.Views;

public partial class NewVmPage : Page, INavigationAware
{
    private readonly ShellState _shell;

    public NewVmViewModel ViewModel { get; }

    public NewVmPage(NewVmViewModel viewModel, ShellState shell)
    {
        _shell = shell;
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        // PasswordBox.Password isn't bindable; the view model clears its copy after Create, so clear the boxes too.
        viewModel.PropertyChanged += OnViewModelChanged;
    }

    public Task OnNavigatedToAsync() => ViewModel.HasActiveRun ? Task.CompletedTask : ViewModel.LoadAsync();

    public Task OnNavigatedFromAsync() => Task.CompletedTask;

    private void AdminPassword_Changed(object sender, RoutedEventArgs e) => ViewModel.AdminPassword = AdminPasswordBox.Password;

    private void AdminPasswordConfirm_Changed(object sender, RoutedEventArgs e) => ViewModel.AdminPasswordConfirm = AdminPasswordConfirmBox.Password;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NewVmViewModel.IsRunning) or nameof(NewVmViewModel.HasFailed))
            _shell.ActiveNewVmPage = ViewModel.HasActiveRun ? this : null;
        if (e.PropertyName == nameof(NewVmViewModel.AdminPassword) && ViewModel.AdminPassword.Length == 0 && AdminPasswordBox.Password.Length > 0)
            AdminPasswordBox.Password = "";
        if (e.PropertyName == nameof(NewVmViewModel.AdminPasswordConfirm) && ViewModel.AdminPasswordConfirm.Length == 0 && AdminPasswordConfirmBox.Password.Length > 0)
            AdminPasswordConfirmBox.Password = "";
    }

    private void Open_Click(object sender, RoutedEventArgs e) => App.MainWindow.NavigateTo(typeof(VmDetailsPage), ViewModel.CreatedVmId);
}
