using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginSensitiveFields
{
    public static HashSet<string> Union(IEnumerable<PluginConfigField>? schema, string? instanceSensitiveFieldNamesJson)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in schema ?? [])
        {
            if (field.Sensitive && !string.IsNullOrWhiteSpace(field.Name))
            {
                names.Add(field.Name);
            }
        }

        foreach (var name in ParseNames(instanceSensitiveFieldNamesJson))
        {
            names.Add(name);
        }

        return names;
    }

    public static string? Merge(string? instanceSensitiveFieldNamesJson, IEnumerable<string> added) =>
        Serialize(ParseNames(instanceSensitiveFieldNamesJson).Concat(added));

    public static string? Serialize(IEnumerable<string> names)
    {
        var distinct = names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return distinct.Length == 0 ? null : JsonSerializer.Serialize(distinct);
    }

    private static IEnumerable<string> ParseNames(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n));
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
