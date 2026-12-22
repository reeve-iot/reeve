using System.Text.Json;

namespace Reeve.Infrastructure.Automations;

public static class TriggerConfiguration
{
    public static Dictionary<string, string> Parse(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
            return new Dictionary<string, string>();

        var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(configurationJson);
        if (parsed == null)
            return new Dictionary<string, string>();

        var result = new Dictionary<string, string>(parsed.Count);
        foreach (var (key, value) in parsed)
        {
            if (TriggerSyncRunner.HostReservedTriggerConfigKeys.Contains(key))
            {
                continue;
            }

            switch (value.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    break;
                case JsonValueKind.String:
                    result[key] = value.GetString() ?? string.Empty;
                    break;
                case JsonValueKind.True:
                    result[key] = "true";
                    break;
                case JsonValueKind.False:
                    result[key] = "false";
                    break;
                default:
                    result[key] = value.GetRawText();
                    break;
            }
        }

        return result;
    }
}
