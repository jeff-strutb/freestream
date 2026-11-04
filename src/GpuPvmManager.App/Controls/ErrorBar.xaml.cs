using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using GpuPvmManager.App.Services;

namespace GpuPvmManager.App.Controls;

public partial class ErrorBar : UserControl
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(
        nameof(Error), typeof(ErrorInfo), typeof(ErrorBar), new PropertyMetadata(null, (d, _) => ((ErrorBar)d).Update()));

    public ErrorBar()
    {
        InitializeComponent();
        // The InfoBar's close button sets IsOpen to false; clear the error so the same error can show again.
        DependencyPropertyDescriptor.FromProperty(Wpf.Ui.Controls.InfoBar.IsOpenProperty, typeof(Wpf.Ui.Controls.InfoBar))
            .AddValueChanged(Bar, (_, _) => { if (!Bar.IsOpen && Error is not null) SetCurrentValue(ErrorProperty, null); });
    }

    /// <summary>The error to show, or null to hide.</summary>
    public ErrorInfo? Error
    {
        get => (ErrorInfo?)GetValue(ErrorProperty);
        set => SetValue(ErrorProperty, value);
    }

    /// <summary>Raised when the user selects Fix (e.g. apply the R1 policy).</summary>
    public event EventHandler<ErrorInfo>? FixRequested;

    private void Update()
    {
        if (Error is not { } e)
        {
            Bar.IsOpen = false;
            return;
        }
        Bar.Severity = e.Severity;
        Bar.Title = e.Title;
        Bar.Message = e.Message;
        DetailsText.Text = e.Details;
        DetailsExpander.Visibility = e.HasDetails ? Visibility.Visible : Visibility.Collapsed;
        FixButton.Visibility = e.HasFix ? Visibility.Visible : Visibility.Collapsed;
        Bar.IsOpen = true;
    }

    private void Fix_Click(object sender, RoutedEventArgs e)
    {
        if (Error is { } info) FixRequested?.Invoke(this, info);
    }
}
