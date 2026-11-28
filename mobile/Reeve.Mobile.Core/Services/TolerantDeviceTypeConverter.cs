using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Services;

public sealed class TolerantDeviceTypeConverter : JsonConverter<DeviceType>
{
    public override DeviceType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            && reader.GetString() is { } name
            && !int.TryParse(name, out _)
            && Enum.TryParse<DeviceType>(name, ignoreCase: true, out var type)
            ? type
            : DeviceType.Unknown;

    public override void Write(Utf8JsonWriter writer, DeviceType value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
