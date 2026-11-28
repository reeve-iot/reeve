using System.Collections.Frozen;
using System.Diagnostics.Metrics;
using OpenTelemetry.Metrics;
using Reeve.Application.Telemetry;
using Reeve.Cluster;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins.Wasm;

namespace Reeve.Api.Telemetry;

public static class ReeveMetricStreams
{
    public const int DefaultCardinalityLimit = 64;

    public const int IdentityCardinalityLimit = 200;

    private static readonly FrozenDictionary<string, int> CardinalityFloors = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["http.server.request.duration"] = 2_000,
        ["aspnetcore.routing.match_attempts"] = 1_000,
        ["reeve_workflow_node_errors_total"] = 1_000,
        ["reeve_workflow_supersession_total"] = 1_000,
        [ObservationMetrics.AppendedTotal] = 1_000,
        ["dotnet.exceptions"] = IdentityCardinalityLimit,
        ["reeve_plugin_errors_total"] = IdentityCardinalityLimit,
        ["reeve_device_commands_total"] = IdentityCardinalityLimit,
        ["reeve_discovery_scan_duration_seconds"] = IdentityCardinalityLimit,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, int> MeterFloors = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [ObservationMetrics.MeterName] = IdentityCardinalityLimit,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static MeterProviderBuilder AddReeveHostMetrics(this MeterProviderBuilder builder, int? configuredCardinalityLimit) =>
        builder
            .AddReeveMetricStreams(configuredCardinalityLimit)
            .AddAspNetCoreInstrumentation()
            .AddRuntimeInstrumentation();

    public static MeterProviderBuilder AddReeveMetricStreams(this MeterProviderBuilder builder, int? configuredCardinalityLimit)
    {
        var defaultLimit = configuredCardinalityLimit is > 0 ? configuredCardinalityLimit.Value : DefaultCardinalityLimit;

        return builder
            .AddView(instrument => new MetricStreamConfiguration
            {
                CardinalityLimit = Math.Max(FloorFor(instrument), defaultLimit),
            })
            .AddMeter(DomainMetrics.MeterName)
            .AddMeter(AnalyticsMetrics.MeterName)
            .AddMeter(WorkloadMetrics.MeterName)
            .AddMeter(MediaPlaneMetrics.MeterName)
            .AddMeter(ObservationMetrics.MeterName)
            .AddMeter(HelperMetrics.MeterName)
            .AddMeter(Reeve.Infrastructure.Observability.KnownSecretRegistry.MeterName)
            .AddMeter(ExtismWasmRuntime.MeterName)
            .AddMeter(Reeve.Infrastructure.Plugins.AlcUnloadMetrics.MeterName)
            .AddMeter(ClusterDiagnostics.Name)
            .AddMeter(PluginTelemetry.MeterNameWildcard);
    }

    private static int FloorFor(Instrument instrument)
    {
        if (CardinalityFloors.TryGetValue(instrument.Name, out var floor))
        {
            return floor;
        }

        if (MeterFloors.TryGetValue(instrument.Meter.Name, out var meterFloor))
        {
            return meterFloor;
        }

        return instrument.Meter.Name.StartsWith(PluginTelemetry.MeterNamePrefix, StringComparison.Ordinal)
            ? IdentityCardinalityLimit
            : 0;
    }
}
