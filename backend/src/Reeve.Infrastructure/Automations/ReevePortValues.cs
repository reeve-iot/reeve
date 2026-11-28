using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Automations;

[JsonConverter(typeof(DevicePortValueJsonConverter))]
public sealed record DevicePortValue(Guid Id)
{
    internal static string Refusal(string portName) => $"Input '{portName}' must be a Device.";

    internal static bool TryReadId(object? value, out Guid id)
    {
        if (value is DevicePortValue device)
        {
            id = device.Id;
            return true;
        }

        id = Guid.Empty;
        return false;
    }
}

[JsonConverter(typeof(RoomPortValueJsonConverter))]
public sealed record RoomPortValue(Guid Id);

public sealed class DevicePortValueJsonConverter : JsonConverter<DevicePortValue>
{
    public override DevicePortValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(PortValueIdJson.Read(ref reader, "Device"));

    public override void Write(Utf8JsonWriter writer, DevicePortValue value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Id.ToString("D"));
}

public sealed class RoomPortValueJsonConverter : JsonConverter<RoomPortValue>
{
    public override RoomPortValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(PortValueIdJson.Read(ref reader, "Room"));

    public override void Write(Utf8JsonWriter writer, RoomPortValue value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Id.ToString("D"));
}

internal static class PortValueIdJson
{
    internal static Guid Read(ref Utf8JsonReader reader, string type)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"A {type} is written as its id string.");
        var text = reader.GetString();
        return Guid.TryParseExact(text, "D", out var id)
            ? id
            : throw new JsonException($"A {type} is written as its id string in D format, not '{text}'.");
    }
}
