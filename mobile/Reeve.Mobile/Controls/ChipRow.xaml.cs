using System.Collections;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;

namespace Reeve.Mobile.Controls;

public partial class ChipRow : ContentView
{
    private const double OverflowEpsilon = 0.5;

    private Func<object, bool>? pendingTarget;
    private bool scrollQueued;

    public static readonly BindableProperty ItemsSourceProperty = BindableProperty.Create(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(ChipRow),
        defaultValue: null,
        propertyChanged: OnItemsSourceChanged);

    public static readonly BindableProperty ItemTemplateProperty = BindableProperty.Create(
        nameof(ItemTemplate),
        typeof(DataTemplate),
        typeof(ChipRow),
        defaultValue: null,
        propertyChanged: OnItemTemplateChanged);

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public ChipRow()
    {
        InitializeComponent();
        ApplyTemplate(ItemTemplate);

        Scroller.SizeChanged += (_, _) => UpdateEdgeFade();
        ChipsHost.SizeChanged += (_, _) => UpdateEdgeFade();
    }

    private static void OnItemTemplateChanged(BindableObject bindable, object oldValue, object newValue)
        => ((ChipRow)bindable).ApplyTemplate(newValue as DataTemplate);

    private static void OnItemsSourceChanged(BindableObject bindable, object oldValue, object newValue)
    {
        var row = (ChipRow)bindable;
        row.Dispatcher.Dispatch(row.UpdateEdgeFade);
    }

    public static bool ShouldShowEdgeFade(double contentWidth, double viewportWidth)
        => viewportWidth > 0 && contentWidth > viewportWidth + OverflowEpsilon;

    public void ScrollToItem(Func<object, bool> isTarget)
    {
        pendingTarget = isTarget;
        if (scrollQueued)
        {
            return;
        }

        scrollQueued = true;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(100), () => _ = ScrollToPendingAsync());
    }

    private async Task ScrollToPendingAsync()
    {
        var isTarget = pendingTarget;
        pendingTarget = null;
        scrollQueued = false;

        try
        {
            if (isTarget is null)
            {
                return;
            }

            foreach (var child in ChipsHost.Children)
            {
                if (child is View { BindingContext: { } item } chip && isTarget(item))
                {
                    if (IsInsideScroller(chip))
                    {
                        await Scroller.ScrollToAsync(chip, ScrollToPosition.MakeVisible, false);
                    }

                    return;
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Chip scroll failed: {exception.Message}");
        }
    }

    private bool IsInsideScroller(Element element)
    {
        for (var parent = element.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, Scroller))
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateEdgeFade()
        => EdgeFade.IsVisible = ShouldShowEdgeFade(ChipsHost.Width, Scroller.Width);

    private void ApplyTemplate(DataTemplate? template)
    {
        var effective = template
            ?? (Resources.TryGetValue("DefaultChipTemplate", out var v) ? v as DataTemplate : null);
        if (effective is not null)
        {
            BindableLayout.SetItemTemplate(ChipsHost, effective);
        }
    }
}
