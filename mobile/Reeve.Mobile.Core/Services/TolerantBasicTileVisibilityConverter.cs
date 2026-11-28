using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices;

namespace Reeve.Mobile.Core.Services;

public sealed class TolerantBasicTileVisibilityConverter : JsonConverter<BasicTileVisibility>
{
    public override BasicTileVisibility Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            if (!reader.TrySkip()) throw new JsonException("visibility value is incomplete.");
            return BasicTileVisibility.Auto;
        }

        var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (string.Equals(name, "shown", StringComparison.OrdinalIgnoreCase)) return BasicTileVisibility.Shown;
        if (string.Equals(name, "hidden", StringComparison.OrdinalIgnoreCase)) return BasicTileVisibility.Hidden;
        return BasicTileVisibility.Auto;
    }

    public override void Write(Utf8JsonWriter writer, BasicTileVisibility value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            BasicTileVisibility.Shown => "shown",
            BasicTileVisibility.Hidden => "hidden",
            _ => "auto",
        });
}
