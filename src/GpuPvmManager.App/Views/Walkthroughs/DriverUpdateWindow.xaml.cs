using GpuPvmManager.App.ViewModels.Walkthroughs;

namespace GpuPvmManager.App.Views.Walkthroughs;

public partial class DriverUpdateWindow : WalkthroughWindow
{
    public DriverUpdateViewModel ViewModel { get; }

    public DriverUpdateWindow(DriverUpdateViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
