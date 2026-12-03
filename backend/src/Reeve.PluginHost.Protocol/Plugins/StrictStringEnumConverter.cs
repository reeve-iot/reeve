using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

internal sealed class StrictStringEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    private static readonly FrozenDictionary<string, TEnum> ValuesByName = Enum.GetNames<TEnum>()
        .ToFrozenDictionary(name => name, Enum.Parse<TEnum>, StringComparer.Ordinal);

    private static readonly FrozenDictionary<TEnum, string> NamesByValue = Enum.GetNames<TEnum>()
        .GroupBy(Enum.Parse<TEnum>)
        .ToFrozenDictionary(group => group.Key, group => group.First());

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !ValuesByName.TryGetValue(reader.GetString()!, out var value))
        {
            throw new JsonException($"A {typeof(TEnum).Name} is exactly one of its defined names.");
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (!NamesByValue.TryGetValue(value, out var name))
        {
            throw new JsonException($"The value is not a defined {typeof(TEnum).Name}.");
        }

        writer.WriteStringValue(name);
    }
}
