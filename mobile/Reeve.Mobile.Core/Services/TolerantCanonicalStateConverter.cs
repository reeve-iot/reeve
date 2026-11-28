using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Services;

public sealed class TolerantCanonicalStateConverter : JsonConverter<IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>>
{
    public override IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A canonical state must be a JSON object.");
        }

        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = reader.GetString()!;
            reader.Read();
            using var value = JsonDocument.ParseValue(ref reader);
            try
            {
                state[key] = value.RootElement.Deserialize<CanonicalCapabilityStateValue>(options);
            }
            catch (JsonException)
            {
            }
        }

        return state;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (key, entry) in value)
        {
            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, entry, options);
        }
        writer.WriteEndObject();
    }
}
