using System.Diagnostics.CodeAnalysis;

namespace Reeve.PluginDeployment;

public static class WorkloadGatewayRoute
{
    public const string PathPrefix = "/ws/workloads/";

    public static string? Compose(string? baseUrl, Guid instanceId)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        var trimmed = baseUrl.Trim().TrimEnd('/');
        var endpointSegment = PathPrefix.TrimEnd('/');
        return trimmed.EndsWith(endpointSegment, StringComparison.OrdinalIgnoreCase)
            ? $"{trimmed}/{instanceId:D}"
            : $"{trimmed}{PathPrefix}{instanceId:D}";
    }

    public static bool TryParseBase(string? baseUrl, [NotNullWhen(true)] out Uri? uri)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            uri = null;
            return false;
        }

        if (Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host))
        {
            return true;
        }

        uri = null;
        return false;
    }
}
