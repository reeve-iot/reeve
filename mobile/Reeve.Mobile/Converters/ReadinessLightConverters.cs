using System.Globalization;
using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.BabyMonitor;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Converters;

public sealed class ReadinessLightToColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            ReadinessLight.Red => "ErrText",
            ReadinessLight.Amber => "WarnText",
            ReadinessLight.Green => "OkText",
            _ => "Mut",
        };
        var dark = MauiApplication.Current?.RequestedTheme == AppTheme.Dark;
        var resources = MauiApplication.Current?.Resources;
        return resources is not null && resources.TryGetValue(key + (dark ? "Dark" : "Light"), out var color) && color is Color found
            ? found
            : Colors.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ReadinessLightToBrushConverter : IValueConverter
{
    private readonly ReadinessLightToColorConverter colours = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => new SolidColorBrush((Color)colours.Convert(value, typeof(Color), parameter, culture));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ReadinessLightToGlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ReadinessLight.Red => "✖",
        ReadinessLight.Amber => "⚠",
        ReadinessLight.Green => "✔",
        _ => "ℹ",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
