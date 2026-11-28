namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class ElapsedClock : ContentView
{
    private const double BaseDigitMinWidth = 47d;

    private const double BaseColonMinWidth = 22d;

    private const double MaxCalibrationFactor = 4d;

    private readonly List<(Label Cell, bool IsSeparator)> cells = [];

    private double digitMinWidth = BaseDigitMinWidth;
    private double separatorMinWidth = BaseColonMinWidth;

    public static readonly BindableProperty TextProperty = BindableProperty.Create(
        nameof(Text),
        typeof(string),
        typeof(ElapsedClock),
        defaultValue: "0:00",
        propertyChanged: OnTextChanged);

    public static readonly BindableProperty CaptionProperty = BindableProperty.Create(
        nameof(Caption),
        typeof(string),
        typeof(ElapsedClock),
        defaultValue: "Elapsed",
        propertyChanged: OnCaptionChanged);

    public static readonly BindableProperty CalibrationProperty = BindableProperty.Create(
        nameof(Calibration),
        typeof(string),
        typeof(ElapsedClock),
        defaultValue: string.Empty,
        propertyChanged: OnCalibrationChanged);

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Caption
    {
        get => (string)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    public string Calibration
    {
        get => (string)GetValue(CalibrationProperty);
        set => SetValue(CalibrationProperty, value);
    }

    public ElapsedClock()
    {
        InitializeComponent();
        TopCaption.Text = Caption;
        BottomCaption.Text = Calibration;
        ApplyText(Text);
    }

    private static void OnTextChanged(BindableObject bindable, object oldValue, object newValue)
        => ((ElapsedClock)bindable).ApplyText(newValue as string);

    private static void OnCaptionChanged(BindableObject bindable, object oldValue, object newValue)
        => ((ElapsedClock)bindable).TopCaption.Text = newValue as string ?? string.Empty;

    private static void OnCalibrationChanged(BindableObject bindable, object oldValue, object newValue)
    {
        var clock = (ElapsedClock)bindable;
        var text = newValue as string ?? string.Empty;
        clock.BottomCaption.Text = text;
        clock.BottomCaption.IsVisible = text.Length > 0;
    }

    private void ApplyText(string? text)
    {
        var value = text ?? string.Empty;

        if (!ShapeMatches(value))
        {
            Rebuild(value);
            return;
        }

        for (var i = 0; i < value.Length; i++)
        {
            cells[i].Cell.Text = value[i].ToString();
        }
    }

    private bool ShapeMatches(string value)
    {
        if (cells.Count != value.Length)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (cells[i].IsSeparator != IsSeparator(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void Rebuild(string value)
    {
        Cells.Children.Clear();
        cells.Clear();

        foreach (var glyph in value)
        {
            var isSeparator = IsSeparator(glyph);
            var cell = new Label
            {
                Text = glyph.ToString(),
                Style = ReadoutStyle(),
                CharacterSpacing = 0,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalOptions = LayoutOptions.Center,
                MinimumWidthRequest = isSeparator ? separatorMinWidth : digitMinWidth,
            };

            var captured = cell;
            var capturedIsSeparator = isSeparator;
            cell.SizeChanged += (_, _) => Calibrate(captured, capturedIsSeparator);

            cells.Add((cell, isSeparator));
            Cells.Children.Add(cell);
        }
    }

    private void Calibrate(Label cell, bool isSeparator)
    {
        var width = cell.Width;
        if (double.IsNaN(width) || width <= 0)
        {
            return;
        }

        if (isSeparator)
        {
            if (width <= separatorMinWidth + 0.5 || width > BaseColonMinWidth * MaxCalibrationFactor)
            {
                return;
            }

            separatorMinWidth = width;
        }
        else
        {
            if (width <= digitMinWidth + 0.5 || width > BaseDigitMinWidth * MaxCalibrationFactor)
            {
                return;
            }

            digitMinWidth = width;
        }

        foreach (var (existing, existingIsSeparator) in cells)
        {
            existing.MinimumWidthRequest = existingIsSeparator ? separatorMinWidth : digitMinWidth;
        }
    }

    private static bool IsSeparator(char glyph) => !char.IsDigit(glyph);

    private Style? ReadoutStyle()
    {
        if (Resources.TryGetValue("ReadoutText", out var local) && local is Style localStyle)
        {
            return localStyle;
        }

        if (Application.Current?.Resources.TryGetValue("ReadoutText", out var app) == true && app is Style appStyle)
        {
            return appStyle;
        }

        return null;
    }
}
