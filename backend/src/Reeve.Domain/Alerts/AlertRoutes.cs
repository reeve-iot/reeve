using System.Text.RegularExpressions;

namespace Reeve.Domain.Alerts;

public static partial class AlertRoutes
{
    public static string? ResolveFixRoute(AlertKindDefinition kind, IReadOnlyDictionary<string, string> parameters)
    {
        if (kind.FixRoute is not { } template) return null;
        var complete = true;
        var route = Placeholder().Replace(template, match =>
        {
            if (parameters.TryGetValue(match.Groups[1].Value, out var value) && value.Length > 0) return Uri.EscapeDataString(value);
            complete = false;
            return string.Empty;
        });
        return complete ? route : null;
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();
}
