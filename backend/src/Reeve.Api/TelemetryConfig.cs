namespace Reeve.Api;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry.Metrics;

public static class TelemetryConfig
{
    public const string PrometheusEnabledKey = "Metrics:PrometheusEnabled";

    public static string? NormalizeOtlpEndpoint(string? configuredEndpoint) =>
        string.IsNullOrWhiteSpace(configuredEndpoint) ? null : configuredEndpoint.Trim();

    public static bool PrometheusEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool?>(PrometheusEnabledKey) ?? false;

    public static IEndpointConventionBuilder? MapPrometheusScrapingEndpoint(WebApplication app, bool enabled)
    {
        if (!enabled)
        {
            return null;
        }

        return app.MapPrometheusScrapingEndpoint();
    }
}
