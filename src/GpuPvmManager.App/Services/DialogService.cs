using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace GpuPvmManager.App.Services;

/// <summary>
/// ContentDialogs with specific primary buttons ("Turn off", not "OK"), the window handle for the native credential
/// prompt, and the standard file, folder and save dialogs (which work in an elevated process).
/// </summary>
public sealed class DialogService(IContentDialogService dialogs)
{
    /// <returns>True when the primary button was chosen.</returns>
    public async Task<bool> ConfirmAsync(string title, string message, string primary, string close = "Cancel", bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };
        return await dialogs.ShowAsync(dialog, CancellationToken.None) == ContentDialogResult.Primary;
    }

    public async Task ShowAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new System.Windows.Controls.TextBox
            {
                Text = message, TextWrapping = TextWrapping.Wrap, IsReadOnly = true, MaxWidth = 460, BorderThickness = new Thickness(0),
            },
            CloseButtonText = "Close",
        };
        await dialogs.ShowAsync(dialog, CancellationToken.None);
    }

    /// <summary>The window prompts belong to: an open walkthrough, else the main window.</summary>
    public static Window ActiveWindow =>
        Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? App.MainWindow;

    public IntPtr WindowHandle => new WindowInteropHelper(ActiveWindow).Handle;

    /// <summary>Routes dialogs to <paramref name="host"/> (a walkthrough window) until the returned scope is disposed.</summary>
    public IDisposable UseHost(ContentDialogHost host, ContentDialogHost restore)
    {
        dialogs.SetDialogHost(host);
        return new Restore(() => dialogs.SetDialogHost(restore));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>One line of text (e.g. a Linux guest's address); null when cancelled.</summary>
    public async Task<string?> PromptTextAsync(string title, string message, string label, string initial, string primary)
    {
        var box = new Wpf.Ui.Controls.TextBox { Text = initial, PlaceholderText = label, MinWidth = 360, Margin = new Thickness(0, 12, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Loaded += (_, _) => box.Focus();
        return await dialogs.ShowAsync(dialog, CancellationToken.None) == ContentDialogResult.Primary && box.Text.Trim().Length > 0
            ? box.Text.Trim()
            : null;
    }

    public Task<string?> PickFolderAsync()
    {
        var d = new OpenFolderDialog();
        return Task.FromResult(d.ShowDialog(ActiveWindow) == true ? d.FolderName : null);
    }

    public Task<string?> PickFileAsync(string description, string extension)
    {
        var d = new OpenFileDialog { Filter = $"{description} (*{extension})|*{extension}", CheckFileExists = true };
        return Task.FromResult(d.ShowDialog(ActiveWindow) == true ? d.FileName : null);
    }

    public Task<string?> PickSaveFileAsync(string suggestedName, string description, string extension)
    {
        var d = new SaveFileDialog { FileName = suggestedName, DefaultExt = extension, Filter = $"{description} (*{extension})|*{extension}" };
        return Task.FromResult(d.ShowDialog(ActiveWindow) == true ? d.FileName : null);
    }
}
