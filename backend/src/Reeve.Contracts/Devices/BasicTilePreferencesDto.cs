using System.Text.Json.Serialization;
using System.Text.Json;

namespace Reeve.Contracts.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<BasicTileVisibility>))]
public enum BasicTileVisibility
{
    [JsonStringEnumMemberName("auto")]
    Auto = 0,
    [JsonStringEnumMemberName("shown")]
    Shown = 1,
    [JsonStringEnumMemberName("hidden")]
    Hidden = 2
}

[JsonConverter(typeof(BasicTilePresentationJsonConverter))]
public enum BasicTilePresentation
{
    Auto = 0,
    Light = 1,
    Outlet = 2
}

/// <summary>Reads a name this build does not know as <see cref="BasicTilePresentation.Auto"/>, so an unknown member
/// never fails a whole device list; writes the names <c>auto</c>, <c>light</c> and <c>outlet</c>.</summary>
public sealed class BasicTilePresentationJsonConverter : JsonConverter<BasicTilePresentation>
{
    public override BasicTilePresentation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            if (!reader.TrySkip()) throw new JsonException("presentsAs value is incomplete.");
            return BasicTilePresentation.Auto;
        }
        var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (string.Equals(name, "light", StringComparison.OrdinalIgnoreCase)) return BasicTilePresentation.Light;
        if (string.Equals(name, "outlet", StringComparison.OrdinalIgnoreCase)) return BasicTilePresentation.Outlet;
        return BasicTilePresentation.Auto;
    }

    public override void Write(Utf8JsonWriter writer, BasicTilePresentation value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            BasicTilePresentation.Light => "light",
            BasicTilePresentation.Outlet => "outlet",
            _ => "auto",
        });
}

[JsonConverter(typeof(BasicTileStateLineJsonConverter))]
public sealed record BasicTileStateLineDto
{
    private BasicTileStateLineDto(bool isAuto, IReadOnlyList<string>? capabilityKeys)
    {
        IsAuto = isAuto;
        CapabilityKeys = capabilityKeys;
    }

    public bool IsAuto { get; }
    public IReadOnlyList<string>? CapabilityKeys { get; }
    public static BasicTileStateLineDto Auto { get; } = new(true, null);
    public static BasicTileStateLineDto FromKeys(IReadOnlyList<string> keys) => new(false, keys);
}

public sealed class BasicTileStateLineJsonConverter : JsonConverter<BasicTileStateLineDto>
{
    public override BasicTileStateLineDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() == "auto") return BasicTileStateLineDto.Auto;
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("State line must be auto or a capability key array.");
        var keys = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("State line keys must be strings.");
            keys.Add(reader.GetString()!);
        }

        return BasicTileStateLineDto.FromKeys(keys.ToArray());
    }

    public override void Write(Utf8JsonWriter writer, BasicTileStateLineDto value, JsonSerializerOptions options)
    {
        if (value.IsAuto)
        {
            writer.WriteStringValue("auto");
            return;
        }

        if (value.CapabilityKeys is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (var key in value.CapabilityKeys) writer.WriteStringValue(key);
        writer.WriteEndArray();
    }
}

public sealed record BasicTilePreferencesDto(
    string QuickAction,
    BasicTileStateLineDto StateLine,
    BasicTileVisibility Visibility)
{
    public BasicTilePresentation PresentsAs { get; init; } = BasicTilePresentation.Auto;
}
