using GpuPvmManager.App.ViewModels.Walkthroughs;

namespace GpuPvmManager.App.Views.Walkthroughs;

public partial class DedicateGpuWindow : WalkthroughWindow
{
    public DedicateGpuViewModel ViewModel { get; }

    public DedicateGpuWindow(DedicateGpuViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
