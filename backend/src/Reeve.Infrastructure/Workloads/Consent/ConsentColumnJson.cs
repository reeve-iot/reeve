using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Workloads.Consent;

public static class ConsentColumnJson
{
    private static readonly JsonSerializerOptions ProfileOptions = CreateProfileOptions();

    public static string SerializeProfile(ConsentedDeploymentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return JsonSerializer.Serialize(profile, ProfileOptions);
    }

    public static string SerializeProfileOrEmpty(ConsentedDeploymentProfile? profile)
        => profile is null ? string.Empty : SerializeProfile(profile);

    public static ConsentedDeploymentProfile? DeserializeProfile(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ConsentedDeploymentProfile>(json, ProfileOptions);

    private static JsonSerializerOptions CreateProfileOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new OrdinalStringSetConverter());
        options.Converters.Add(new OrdinalKeyOrderConverter<WorkloadPrivilegeRequirements>());
        options.Converters.Add(new OrdinalKeyOrderConverter<IReadOnlyList<string>>());
        return options;
    }

    private sealed class OrdinalStringSetConverter : JsonConverter<IReadOnlySet<string>>
    {
        public override IReadOnlySet<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new HashSet<string>(JsonSerializer.Deserialize<List<string>>(ref reader, options) ?? [], StringComparer.Ordinal);

        public override void Write(Utf8JsonWriter writer, IReadOnlySet<string> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }
    }

    private sealed class OrdinalKeyOrderConverter<TValue> : JsonConverter<IReadOnlyDictionary<string, TValue>>
    {
        public override IReadOnlyDictionary<string, TValue> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<Dictionary<string, TValue>>(ref reader, options)
               ?? new Dictionary<string, TValue>(StringComparer.Ordinal);

        public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, TValue> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var pair in value.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(pair.Key);
                JsonSerializer.Serialize(writer, pair.Value, options);
            }

            writer.WriteEndObject();
        }
    }
}
