using System.Globalization;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Gateway;

public static class WorkloadSessionDiagnosticsCurlProbe
{
    public const string TokenPlaceholder = "<REEVE_WORKLOAD_TOKEN>";

    public const string UrlPlaceholder = "<EXTERNAL_GATEWAY_URL>";

    private const string SampleWebSocketKey = "dGhlIHNhbXBsZSBub25jZQ==";

    public static string Build(string? externalGatewayUrl, Guid instanceId)
    {
        var baseUrl = NormalizeBaseUrl(externalGatewayUrl);
        var instanceSegment = instanceId.ToString("D", CultureInfo.InvariantCulture);
        var url = $"{baseUrl}{WorkloadGatewayRoute.PathPrefix}{instanceSegment}";

        return
            "curl --include \\\n" +
            "  --header \"Connection: Upgrade\" \\\n" +
            "  --header \"Upgrade: websocket\" \\\n" +
            "  --header \"Sec-WebSocket-Version: 13\" \\\n" +
            $"  --header \"Sec-WebSocket-Key: {SampleWebSocketKey}\" \\\n" +
            $"  --header \"Authorization: Bearer {TokenPlaceholder}\" \\\n" +
            $"  \"{url}\"";
    }

    private static string NormalizeBaseUrl(string? externalGatewayUrl)
    {
        if (string.IsNullOrWhiteSpace(externalGatewayUrl))
        {
            return UrlPlaceholder;
        }

        var value = externalGatewayUrl.Trim();

        if (value.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            value = string.Concat("https://", value.AsSpan("wss://".Length));
        }
        else if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            value = string.Concat("http://", value.AsSpan("ws://".Length));
        }

        return value.TrimEnd('/');
    }
}
