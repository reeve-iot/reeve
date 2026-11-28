using System.Text.Json;

namespace Reeve.Application.Blueprints;

public static class BlueprintDefaultBindings
{
    /// <summary>
    /// Returns a copy of <paramref name="bindings"/> in which every input that is missing or null
    /// takes its declared default, as the JSON value a client would send (so validation, substitution and storage
    /// treat it like any explicit binding). An explicit value, including false or 0, always wins.
    /// </summary>
    public static Dictionary<string, object?> Apply(
        IReadOnlyDictionary<string, object?>? bindings,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        var merged = bindings == null
            ? new Dictionary<string, object?>()
            : bindings.ToDictionary(kv => kv.Key, kv => kv.Value);

        foreach (var input in inputDefinitions)
        {
            if (input.Default == null) continue;
            if (merged.TryGetValue(input.Name, out var bound) && !IsNull(bound)) continue;
            merged[input.Name] = input.Default as JsonElement? ?? JsonSerializer.SerializeToElement(input.Default);
        }

        return merged;
    }

    private static bool IsNull(object? value)
        => value == null || value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };
}
