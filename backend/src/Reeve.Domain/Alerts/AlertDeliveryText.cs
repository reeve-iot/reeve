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
            : BoundedText.Cap(kind.DisplayName, TitleLimit);
        var suffix = "\n" + PagePath;
        return new AlertDeliveryText(title, BoundedText.Cap(alertMessage, MessageLimit - suffix.Length) + suffix);
    }

    private static string Attributed(string instanceName, string kindName)
    {
        var tail = ": " + kindName;
        return BoundedText.Cap(instanceName, Math.Max(0, TitleLimit - tail.Length)) + tail;
    }
}
