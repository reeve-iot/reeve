using System.Globalization;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Converters;

public sealed class DeviceUnreachableConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is TypedDeviceSummaryResponse device && DeviceReachability.IsUnreachable(device);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
