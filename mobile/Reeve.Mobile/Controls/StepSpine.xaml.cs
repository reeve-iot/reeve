namespace Reeve.Mobile.Controls;

public partial class StepSpine : ContentView
{
    public const int SegmentCount = 4;

    public static readonly BindableProperty CurrentProperty = BindableProperty.Create(
        nameof(Current),
        typeof(int),
        typeof(StepSpine),
        defaultValue: 1,
        propertyChanged: OnCurrentChanged,
        coerceValue: CoerceCurrent);

    public int Current
    {
        get => (int)GetValue(CurrentProperty);
        set => SetValue(CurrentProperty, value);
    }

    public StepSpine()
    {
        InitializeComponent();
        Apply(Current);
    }

    private static object CoerceCurrent(BindableObject bindable, object value)
        => Math.Clamp((int)value, 1, SegmentCount);

    private static void OnCurrentChanged(BindableObject bindable, object oldValue, object newValue)
        => ((StepSpine)bindable).Apply((int)newValue);

    private void Apply(int current)
    {
        SetSegment(Done1, Now1, index: 1, current);
        SetSegment(Done2, Now2, index: 2, current);
        SetSegment(Done3, Now3, index: 3, current);
        SetSegment(Done4, Now4, index: 4, current);
    }

    private static void SetSegment(BoxView done, BoxView now, int index, int current)
    {
        done.IsVisible = index < current;
        now.IsVisible = index == current;
    }
}
