using GpuPvmManager.App.ViewModels.Walkthroughs;

namespace GpuPvmManager.App.Views.Walkthroughs;

public partial class FirstRunWindow : WalkthroughWindow
{
    public FirstRunViewModel ViewModel { get; }

    public FirstRunWindow(FirstRunViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
