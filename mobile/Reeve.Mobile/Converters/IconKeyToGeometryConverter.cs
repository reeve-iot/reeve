using System.Globalization;
using Microsoft.Maui.Controls.Shapes;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Converters;

public sealed class IconKeyToGeometryConverter : IValueConverter
{
    private const string Fallback = "IconUnknown";

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var resources = MauiApplication.Current?.Resources;
        if (resources is null)
        {
            return null;
        }

        if (value is string key && resources.TryGetValue(key, out var found) && found is Geometry geometry)
        {
            return geometry;
        }

        return resources.TryGetValue(Fallback, out var unknown) ? unknown as Geometry : null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
