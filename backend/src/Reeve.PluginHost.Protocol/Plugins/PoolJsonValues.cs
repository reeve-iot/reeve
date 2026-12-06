using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class PoolJsonValues
{
    public static object? ToClr(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var integral) ? integral : (object)value.GetDouble(),
        _ => value,
    };

    public static IReadOnlyDictionary<string, object?>? ToClr(IReadOnlyDictionary<string, JsonElement>? values) =>
        values?.ToDictionary(pair => pair.Key, pair => ToClr(pair.Value));
}
