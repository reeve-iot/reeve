namespace Reeve.Domain.Alerts;

public sealed record AlertDeliveryText(string Title, string Message)
{
    public const int TitleLimit = 200;
    public const int MessageLimit = 4000;
    public const string PagePath = "/app/system/alerts";

    public static AlertDeliveryText Compose(AlertKindDefinition kind, string? pluginInstanceName, string alertMessage)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(alertMessage);
        var title = !string.IsNullOrWhiteSpace(pluginInstanceName)
            ? Attributed(pluginInstanceName.Trim(), kind.DisplayName)
            : Cap(kind.DisplayName, TitleLimit);
        var suffix = "\n" + PagePath;
        return new AlertDeliveryText(title, Cap(alertMessage, MessageLimit - suffix.Length) + suffix);
    }

    private static string Attributed(string instanceName, string kindName)
    {
        var tail = ": " + kindName;
        return Cap(instanceName, Math.Max(0, TitleLimit - tail.Length)) + tail;
    }

    public static string Cap(string value, int limit)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= limit) return value;
        var end = limit > 0 && char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
        return value[..end];
    }
}
