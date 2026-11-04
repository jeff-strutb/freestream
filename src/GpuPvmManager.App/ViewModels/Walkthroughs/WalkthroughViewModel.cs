using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GpuPvmManager.Core.Operations;
using Wpf.Ui.Controls;

namespace GpuPvmManager.App.ViewModels.Walkthroughs;

/// <summary>
/// Remote Codec's walkthrough: pages with a footer of Not Now (first page) or Back on the left, page dots in the
/// centre and Continue / Done (accent) on the right.
/// </summary>
public abstract partial class WalkthroughViewModel : ObservableObject
{
    [ObservableProperty] private int _pageIndex;
    [ObservableProperty] private bool _isBusy;

    public abstract int PageCount { get; }

    /// <summary>The window's title bar text.</summary>
    public abstract string WindowTitle { get; }

    public event EventHandler? CloseRequested;

    public virtual string LeftText => PageIndex == 0 ? "Not Now" : "Back";
    public virtual bool LeftVisible => !IsBusy;
    public virtual string RightText => PageIndex == PageCount - 1 ? "Done" : "Continue";
    public virtual bool RightEnabled => !IsBusy;
    public virtual bool RightVisible => true;

    public bool IsPage0 => PageIndex == 0;
    public bool IsPage1 => PageIndex == 1;
    public bool IsPage2 => PageIndex == 2;
    public bool IsPage3 => PageIndex == 3;
    public bool IsPage4 => PageIndex == 4;

    partial void OnPageIndexChanged(int value) => RefreshFooter();
    partial void OnIsBusyChanged(bool value) => RefreshFooter();

    protected void RefreshFooter()
    {
        foreach (var p in new[] { nameof(LeftText), nameof(LeftVisible), nameof(RightText), nameof(RightEnabled), nameof(RightVisible),
                     nameof(IsPage0), nameof(IsPage1), nameof(IsPage2), nameof(IsPage3), nameof(IsPage4) })
            OnPropertyChanged(p);
    }

    protected void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void Left()
    {
        if (PageIndex == 0) Close();
        else PageIndex--;
    }

    [RelayCommand]
    private async Task RightAsync()
    {
        if (!await OnContinueAsync()) return;
        if (PageIndex >= PageCount - 1) Close();
        else PageIndex++;
    }

    /// <summary>Runs before leaving the current page; false keeps the page.</summary>
    protected virtual Task<bool> OnContinueAsync() => Task.FromResult(true);
}

/// <summary>A step in a walkthrough's progress list; ticks itself off.</summary>
public sealed partial class StepItem(string name, string title) : ObservableObject
{
    public string Name { get; } = name;
    public string Title { get; } = title;

    [ObservableProperty] private StepState _state = StepState.Pending;
    [ObservableProperty] private string _detail = "";

    public SymbolRegular Symbol => State switch
    {
        StepState.Done => SymbolRegular.CheckmarkCircle24,
        StepState.Failed => SymbolRegular.ErrorCircle24,
        StepState.Skipped => SymbolRegular.SubtractCircle24,
        StepState.Running => SymbolRegular.ArrowSync24,
        _ => SymbolRegular.Circle24,
    };

    public string ToneKey => State switch
    {
        StepState.Done => "SystemFillColorSuccessBrush",
        StepState.Failed => "SystemFillColorCriticalBrush",
        StepState.Running => "AccentTextFillColorPrimaryBrush",
        _ => "TextFillColorTertiaryBrush",
    };

    public bool IsRunning => State == StepState.Running;

    partial void OnStateChanged(StepState value)
    {
        OnPropertyChanged(nameof(Symbol));
        OnPropertyChanged(nameof(ToneKey));
        OnPropertyChanged(nameof(IsRunning));
    }

    public static ObservableCollection<StepItem> From(IEnumerable<(string Name, string Title)> steps) =>
        new(steps.Select(s => new StepItem(s.Name, s.Title)));

    public static void Apply(IEnumerable<StepItem> items, OperationRecord op)
    {
        foreach (var i in items)
            if (op.Steps.FirstOrDefault(s => s.Name == i.Name) is { } s)
            {
                i.State = s.State;
                i.Detail = s.Detail ?? "";
            }
    }
}
