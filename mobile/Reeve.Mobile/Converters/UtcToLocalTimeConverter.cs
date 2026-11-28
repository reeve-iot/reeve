using System.Globalization;

namespace Reeve.Mobile.Converters;

public sealed class UtcToLocalTimeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var format = parameter as string ?? "yyyy-MM-dd HH:mm:ss";
        return value switch
        {
            DateTimeOffset offset => offset.ToLocalTime().ToString(format, CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToLocalTime().ToString(format, CultureInfo.InvariantCulture),
            _ => value,
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
