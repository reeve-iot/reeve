namespace Reeve.Application.Plugins;

public static class PluginTypeIdRule
{
    public static bool IsPadded(string? pluginTypeId) =>
        pluginTypeId is not null && !string.Equals(pluginTypeId, pluginTypeId.Trim(), StringComparison.Ordinal);

    public static bool IsUnroutable(string? pluginTypeId) =>
        pluginTypeId is not null && pluginTypeId.Contains('/', StringComparison.Ordinal);

    public static bool ClaimsReservedStorageNamespace(string? pluginTypeId) =>
        pluginTypeId is not null
        && (pluginTypeId.Contains(':', StringComparison.Ordinal) || pluginTypeId.Trim() is "." or "..");
}
