using OpenTelemetry.Metrics;

namespace Reeve.Api.Telemetry;

public static class ReeveOtlpMetricsExporter
{
    public static MeterProviderBuilder AddReeveOtlpMetricsExporter(this MeterProviderBuilder metrics, string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint))
        {
            return metrics;
        }

        return metrics.AddOtlpExporter(otlp =>
        {
            otlp.Endpoint = new Uri(endpoint);
            otlp.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
        });
    }
}
