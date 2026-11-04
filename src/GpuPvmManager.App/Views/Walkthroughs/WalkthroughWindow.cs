using System.Windows;
using GpuPvmManager.App.Services;
using GpuPvmManager.App.ViewModels.Walkthroughs;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GpuPvmManager.App.Views.Walkthroughs;

/// <summary>
/// Remote Codec's walkthrough window: 700 × 620 of content, Mica, owned by the main window and centred on it, not
/// resizable. While it's open, dialogs (Shut down, Turn off, Remove…) appear in it, not behind it.
/// </summary>
public class WalkthroughWindow : FluentWindow
{
    private IDisposable? _dialogScope;

    public WalkthroughWindow()
    {
        Width = 700;
        Height = 620 + 32;   // content + title bar
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowBackdropType = WindowBackdropType.Mica;
        ExtendsContentIntoTitleBar = true;
        if (Application.Current.MainWindow is { IsLoaded: true } owner && !ReferenceEquals(owner, this)) Owner = owner;
        Loaded += (_, _) =>
        {
            SystemThemeWatcher.Watch(this);
            if (FindName("DialogHost") is ContentDialogHost host)
                _dialogScope = App.Services.GetRequiredService<DialogService>().UseHost(host, App.MainWindow.DialogHost);
        };
        Closed += (_, _) => _dialogScope?.Dispose();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is WalkthroughViewModel old) old.CloseRequested -= OnCloseRequested;
            if (e.NewValue is WalkthroughViewModel vm) vm.CloseRequested += OnCloseRequested;
        };
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
