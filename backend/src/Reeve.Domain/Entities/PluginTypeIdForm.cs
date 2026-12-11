namespace Reeve.Domain.Entities;

public static class PluginTypeIdForm
{
    public const string Rule = "a plugin type id is lower case and has no leading or trailing whitespace";

    public static bool IsCanonical(string? pluginTypeId) =>
        !string.IsNullOrWhiteSpace(pluginTypeId)
        && string.Equals(pluginTypeId, pluginTypeId.Trim(), StringComparison.Ordinal)
        && string.Equals(pluginTypeId, pluginTypeId.ToLowerInvariant(), StringComparison.Ordinal);

    public static string Require(string pluginTypeId, string paramName) =>
        IsCanonical(pluginTypeId)
            ? pluginTypeId
            : throw new ArgumentException($"Plugin type id '{pluginTypeId}' is not canonical: {Rule}.", paramName);
}
