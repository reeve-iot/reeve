using System.Text.Json;

namespace Reeve.Infrastructure.Automations.Triggers;

internal static class TriggerConfigJson
{
    public static Dictionary<string, JsonElement>? Parse(string? configurationJson) =>
        string.IsNullOrWhiteSpace(configurationJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(configurationJson);

    public static string? Text(IReadOnlyDictionary<string, JsonElement>? config, string name)
        => config is not null && config.TryGetValue(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => value.GetString(),
                _ => value.GetRawText(),
            }
            : null;

    public static bool IsPresent(IReadOnlyDictionary<string, JsonElement>? config, string name)
        => config is not null
           && config.TryGetValue(name, out var value)
           && value.ValueKind != JsonValueKind.Null
           && !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));
}
