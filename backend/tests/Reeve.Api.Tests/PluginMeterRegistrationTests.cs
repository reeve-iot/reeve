using System.Diagnostics.Metrics;
using AwesomeAssertions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Reeve.Api.Telemetry;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Api.Tests;

public sealed class PluginMeterRegistrationTests
{
    private sealed class CapturingMetricExporter : BaseExporter<Metric>
    {
        public readonly List<string> ExportedMeterNames = new();
        public readonly List<string> ExportedMetricNames = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                ExportedMeterNames.Add(metric.MeterName);
                ExportedMetricNames.Add(metric.Name);
            }
            return ExportResult.Success;
        }
    }

    [Fact]
    public void MeterProvider_with_the_plugin_wildcard_collects_any_plugin_namespaced_meter()
    {
        var exporter = new CapturingMetricExporter();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddReeveMetricStreams(configuredCardinalityLimit: null)
            .AddReader(new PeriodicExportingMetricReader(
                exporter, exportIntervalMilliseconds: Timeout.Infinite))
            .Build();

        using var matterMeter = new Meter("Reeve.Plugins.Matter");
        using var otherPluginMeter = new Meter("Reeve.Plugins.SomeFuturePlugin");
        using var poolMeter = new Meter(Reeve.Infrastructure.Plugins.Pools.PoolMeters.MeterName);
        using var unrelatedMeter = new Meter("Some.Other.Library");
        matterMeter.CreateCounter<long>("reeve_matter_commissioning_total").Add(1);
        otherPluginMeter.CreateCounter<long>("some_future_metric").Add(1);
        poolMeter.CreateCounter<long>("reeve_pool_restarts_total").Add(1);
        unrelatedMeter.CreateCounter<long>("unrelated_metric").Add(1);

        provider!.ForceFlush(5000);

        exporter.ExportedMeterNames.Should().Contain("Reeve.Plugins.Matter",
            "the Matter plugin's meter must be collected via the namespace wildcard");
        exporter.ExportedMeterNames.Should().Contain("Reeve.Plugins.SomeFuturePlugin",
            "the wildcard must collect ANY plugin-namespaced meter, proving it is generic");
        exporter.ExportedMeterNames.Should().Contain(Reeve.Infrastructure.Plugins.Pools.PoolMeters.MeterName,
            "the host must export the pool diagnostics");
        exporter.ExportedMeterNames.Should().NotContain("Some.Other.Library",
            "the wildcard must be scoped to the plugin namespace, not everything");
    }

    [Fact]
    public void The_restart_counter_is_exported_through_the_registered_meter()
    {
        var exporter = new CapturingMetricExporter();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddReeveMetricStreams(configuredCardinalityLimit: null)
            .AddReader(new PeriodicExportingMetricReader(
                exporter, exportIntervalMilliseconds: Timeout.Infinite))
            .Build();

        using var poolMeter = new Meter(Reeve.Infrastructure.Plugins.Pools.PoolMeters.MeterName);
        poolMeter.CreateCounter<long>("reeve_pool_restarts_total").Add(1, new KeyValuePair<string, object?>("pool_id", "default"));

        provider!.ForceFlush(5000);

        exporter.ExportedMetricNames.Should().Contain("reeve_pool_restarts_total");
    }

    [Fact]
    public void MeterProvider_collects_cluster_diagnostics_measurements()
    {
        var exporter = new CapturingMetricExporter();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddReeveMetricStreams(configuredCardinalityLimit: null)
            .AddReader(new PeriodicExportingMetricReader(
                exporter, exportIntervalMilliseconds: Timeout.Infinite))
            .Build();

        using var clusterMeter = new Meter(ClusterDiagnostics.Name);
        clusterMeter.CreateCounter<long>("cluster_meter_registration_probe").Add(1);

        provider!.ForceFlush(5000);

        exporter.ExportedMeterNames.Should().Contain(ClusterDiagnostics.Name,
            "cluster diagnostics measurements must be exported by the host");
        exporter.ExportedMetricNames.Should().Contain("cluster_meter_registration_probe");
    }
}
