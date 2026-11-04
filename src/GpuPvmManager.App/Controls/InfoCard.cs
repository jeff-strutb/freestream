using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace GpuPvmManager.App.Controls;

/// <summary>Remote Codec's tint names, mapped to WinUI 3 theme brushes.</summary>
public enum Tone { Accent, Success, Caution, Critical, Attention, Neutral }

/// <summary>
/// Remote Codec's info card: a tinted icon, a bold title and one line of reason, on a card. Cards in a row share
/// the tallest height (put them in a <see cref="CardRow"/>).
/// </summary>
public sealed class InfoCard : Border
{
    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(nameof(Symbol), typeof(SymbolRegular), typeof(InfoCard),
        new PropertyMetadata(SymbolRegular.Info24, (d, _) => ((InfoCard)d).Build()));
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(Tone), typeof(InfoCard),
        new PropertyMetadata(Tone.Accent, (d, _) => ((InfoCard)d).Build()));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(InfoCard),
        new PropertyMetadata("", (d, _) => ((InfoCard)d).Build()));
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(nameof(Detail), typeof(string), typeof(InfoCard),
        new PropertyMetadata("", (d, _) => ((InfoCard)d).Build()));

    public SymbolRegular Symbol { get => (SymbolRegular)GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }
    public Tone Tone { get => (Tone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Detail { get => (string)GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    public InfoCard()
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(16);
        SetResourceReference(BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        SetResourceReference(BorderBrushProperty, "CardStrokeColorDefaultBrush");
        Build();
    }

    public static string BrushKey(Tone t) => t switch
    {
        Tone.Success => "SystemFillColorSuccessBrush",
        Tone.Caution => "SystemFillColorCautionBrush",
        Tone.Critical => "SystemFillColorCriticalBrush",
        Tone.Attention => "SystemFillColorAttentionBrush",
        Tone.Neutral => "TextFillColorSecondaryBrush",
        _ => "AccentTextFillColorPrimaryBrush",
    };

    private void Build()
    {
        var icon = new SymbolIcon { Symbol = Symbol, FontSize = 22, Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top };
        icon.SetResourceReference(IconElement.ForegroundProperty, BrushKey(Tone));
        var title = new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var detail = new TextBlock { Text = Detail, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        text.Children.Add(title);
        text.Children.Add(detail);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        Child = grid;
        System.Windows.Automation.AutomationProperties.SetName(this, $"{Title}. {Detail}");
    }
}

/// <summary>Cards side by side, each as tall as the tallest, 12 px apart (Remote Codec's card_row).</summary>
public sealed class CardRow : Panel
{
    public double Gap { get; set; } = 12;

    protected override Size MeasureOverride(Size available)
    {
        var n = InternalChildren.Count;
        if (n == 0) return default;
        var w = double.IsInfinity(available.Width) ? 300 : (available.Width - Gap * (n - 1)) / n;
        double h = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Measure(new Size(w, double.PositiveInfinity));
            h = Math.Max(h, c.DesiredSize.Height);
        }
        return new Size(double.IsInfinity(available.Width) ? w * n + Gap * (n - 1) : available.Width, h);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var n = InternalChildren.Count;
        if (n == 0) return final;
        var w = (final.Width - Gap * (n - 1)) / n;
        for (var i = 0; i < n; i++)
            InternalChildren[i].Arrange(new Rect(i * (w + Gap), 0, w, final.Height));
        return final;
    }
}

/// <summary>Page dots: 8 px, 8 px apart, the current one in the accent colour.</summary>
public sealed class PageDots : StackPanel
{
    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(nameof(Count), typeof(int), typeof(PageDots),
        new PropertyMetadata(0, (d, _) => ((PageDots)d).Build()));
    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(nameof(Index), typeof(int), typeof(PageDots),
        new PropertyMetadata(0, (d, _) => ((PageDots)d).Build()));

    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }
    public int Index { get => (int)GetValue(IndexProperty); set => SetValue(IndexProperty, value); }

    public PageDots()
    {
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetName(this, "Progress");
    }

    private void Build()
    {
        Children.Clear();
        for (var i = 0; i < Count; i++)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0) };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, i == Index ? "AccentFillColorDefaultBrush" : "ControlStrongStrokeColorDefaultBrush");
            Children.Add(dot);
        }
        System.Windows.Automation.AutomationProperties.SetName(this, $"Page {Index + 1} of {Count}");
    }
}
