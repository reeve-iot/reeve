using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginConfigRequiredFields
{
    public static IReadOnlyDictionary<string, string> WithDeclaredDefaults(
        IReadOnlyCollection<PluginConfigField> schema, IReadOnlyDictionary<string, string>? config, bool blankIsMissing,
        IReadOnlySet<string> configHostFields)
    {
        var filled = new Dictionary<string, string>(config ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var field in schema)
        {
            if (field.Required
                && !configHostFields.Contains(field.Name)
                && !string.IsNullOrWhiteSpace(field.DefaultValue)
                && (!filled.TryGetValue(field.Name, out var current) || (blankIsMissing && string.IsNullOrWhiteSpace(current))))
            {
                filled[field.Name] = field.DefaultValue;
            }
        }

        return filled;
    }

    public static IReadOnlyList<string> Missing(
        IReadOnlyCollection<PluginConfigField> schema, IReadOnlyDictionary<string, string>? config) =>
        schema
            .Where(f => f.Required)
            .Where(f => config is null || !config.TryGetValue(f.Name, out var value) || string.IsNullOrWhiteSpace(value))
            .Select(f => f.Name)
            .ToArray();
}
