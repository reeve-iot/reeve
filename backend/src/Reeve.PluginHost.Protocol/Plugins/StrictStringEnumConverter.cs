using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

internal sealed class StrictStringEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    private static readonly JsonConverter<TEnum> Names = (JsonConverter<TEnum>)new JsonStringEnumConverter<TEnum>(namingPolicy: null, allowIntegerValues: false)
        .CreateConverter(typeof(TEnum), new JsonSerializerOptions())!;

    private static readonly FrozenDictionary<string, TEnum> ValuesByName = Enum.GetValues<TEnum>()
        .Distinct()
        .ToFrozenDictionary(NameOf, value => value, StringComparer.Ordinal);

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !ValuesByName.TryGetValue(reader.GetString()!, out var value))
        {
            throw new JsonException($"A {typeof(TEnum).Name} is exactly one of the names it is written with.");
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        Names.Write(writer, value, options);

    private static string NameOf(TEnum value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Names.Write(writer, value, new JsonSerializerOptions());
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        reader.Read();
        return reader.GetString()!;
    }
}
