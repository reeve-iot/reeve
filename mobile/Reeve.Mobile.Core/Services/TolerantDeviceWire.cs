using System.Text.Json;

namespace Reeve.Mobile.Core.Services;

public static class TolerantDeviceWire
{
    public static JsonSerializerOptions Apply(JsonSerializerOptions options)
    {
        options.Converters.Add(new TolerantDeviceTypeConverter());
        options.Converters.Add(new TolerantAvailabilityDescriptorConverter());
        options.Converters.Add(new TolerantCanonicalStateConverter());
        options.Converters.Add(new TolerantBasicTileVisibilityConverter());
        return options;
    }
}
