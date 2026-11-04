using GpuPvmManager.App.ViewModels.Walkthroughs;

namespace GpuPvmManager.App.Views.Walkthroughs;

public partial class LinuxSetupWindow : WalkthroughWindow
{
    public LinuxSetupViewModel ViewModel { get; }

    public LinuxSetupWindow(LinuxSetupViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
