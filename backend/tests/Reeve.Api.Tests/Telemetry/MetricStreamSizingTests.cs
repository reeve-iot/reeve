using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Reeve.Api.Telemetry;
using Reeve.Application.Helpers;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Api.Tests.Telemetry;

public sealed class MetricStreamSizingTests
{
    private const string OverflowTag = "otel.metric.overflow";
    private const string AspNetCoreHostingMeter = "Microsoft.AspNetCore.Hosting";
    private const string AspNetCoreRoutingMeter = "Microsoft.AspNetCore.Routing";
    private const string RunTag = "stream_sizing.run";

    private sealed record ExportedPoint(string MetricName, IReadOnlyDictionary<string, object?> Tags, long Count, double[] Bounds)
    {
        public bool IsOverflow => Tags.TryGetValue(OverflowTag, out var value) && value is true;
    }

    private sealed class RunScopedMeterFactory(IMeterFactory inner, string run) : IMeterFactory
    {
        public Meter Create(MeterOptions options) =>
            inner.Create(new MeterOptions(options.Name)
            {
                Version = options.Version,
                Tags = [.. options.Tags ?? [], new KeyValuePair<string, object?>(RunTag, run)],
            });

        public void Dispose()
        {
        }
    }

    private sealed class CapturingExporter(string run) : BaseExporter<Metric>
    {
        public List<ExportedPoint> Points { get; } = [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.MeterTags?.Any(tag => tag.Key == RunTag && Equals(tag.Value, run)) != true)
                {
                    continue;
                }

                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, object?>();
                    foreach (var tag in point.Tags)
                    {
                        tags[tag.Key] = tag.Value;
                    }

                    var bounds = new List<double>();
                    long count = 0;
                    if (metric.MetricType == MetricType.Histogram)
                    {
                        foreach (var bucket in point.GetHistogramBuckets())
                        {
                            bounds.Add(bucket.ExplicitBound);
                        }
                        count = point.GetHistogramCount();
                    }
                    else if (metric.MetricType is MetricType.LongSum or MetricType.LongSumNonMonotonic)
                    {
                        count = point.GetSumLong();
                    }

                    Points.Add(new ExportedPoint(metric.Name, tags, count, bounds.ToArray()));
                }
            }
            return ExportResult.Success;
        }
    }

    private static List<ExportedPoint> Collect(int? configuredLimit, string metricName, Action<IMeterFactory> record)
    {
        var run = Guid.NewGuid().ToString("N");
        var exporter = new CapturingExporter(run);
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = new RunScopedMeterFactory(services.GetRequiredService<IMeterFactory>(), run);

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddReeveMetricStreams(configuredLimit)
            .AddMeter(AspNetCoreHostingMeter)
            .AddMeter(AspNetCoreRoutingMeter)
            .AddReader(new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: Timeout.Infinite))
            .Build();

        record(meterFactory);
        provider.ForceFlush(5000);

        return exporter.Points.Where(p => p.MetricName == metricName).ToList();
    }

    private static Meter PluginMeter(IMeterFactory factory) =>
        factory.Create($"{PluginTelemetry.MeterNamePrefix}StreamSizing.{Guid.NewGuid():N}");

    private static List<ExportedPoint> RecordDistinctValues(int? configuredLimit, int distinctValues) =>
        RecordDistinctValues(configuredLimit, distinctValues, factory => factory.Create(HelperMetrics.MeterName));

    private static List<ExportedPoint> RecordDistinctValues(int? configuredLimit, int distinctValues, Func<IMeterFactory, Meter> meter)
    {
        var metricName = $"stream_sizing_probe_{Guid.NewGuid():N}";
        return Collect(configuredLimit, metricName, factory =>
        {
            var counter = meter(factory).CreateCounter<long>(metricName);
            for (var i = 0; i < distinctValues; i++)
            {
                counter.Add(1, new KeyValuePair<string, object?>("key", i));
            }
        });
    }

    [Fact]
    public void A_stream_past_its_configured_limit_folds_further_series_into_the_overflow_series()
    {
        var points = RecordDistinctValues(configuredLimit: 50, distinctValues: 100);

        points.Should().ContainSingle(p => p.IsOverflow);
        points.Count(p => !p.IsOverflow).Should().BeLessThanOrEqualTo(50);
        points.Sum(p => p.Count).Should().Be(100, "an overflowing measurement is folded, not dropped");
    }

    [Fact]
    public void A_configured_limit_above_the_series_count_keeps_every_series()
    {
        var points = RecordDistinctValues(configuredLimit: 500, distinctValues: 300);

        points.Should().NotContain(p => p.IsOverflow);
        points.Should().HaveCount(300);
    }

    [Fact]
    public void An_unset_limit_still_bounds_an_ordinary_stream_well_below_the_sdk_default()
    {
        var points = RecordDistinctValues(configuredLimit: null, distinctValues: 1_000);

        points.Should().ContainSingle(p => p.IsOverflow,
            "the SDK default of 2 000 points per stream is what pre-allocated tens of megabytes");
    }

    [Theory]
    [InlineData(null, 600)]
    [InlineData(1_500, 1_200)]
    public void Workflow_supersession_keeps_a_series_per_workflow(int? configuredLimit, int workflows)
    {
        var points = Collect(configuredLimit, "reeve_workflow_supersession_total", factory =>
        {
            var metrics = new DomainMetrics(factory);
            for (var i = 0; i < workflows; i++)
            {
                metrics.RecordWorkflowSupersession(Guid.NewGuid(), "single", "skipped");
            }
        });

        points.Should().NotContain(p => p.IsOverflow);
        points.Where(p => (string?)p.Tags["mode"] == "single").Should().HaveCountGreaterThanOrEqualTo(workflows);
    }

    [Fact]
    public void Workflow_node_errors_keep_a_series_per_exception_type()
    {
        const int exceptionTypes = 600;
        var points = Collect(null, "reeve_workflow_node_errors_total", factory =>
        {
            var metrics = new DomainMetrics(factory);
            for (var i = 0; i < exceptionTypes; i++)
            {
                metrics.RecordWorkflowNodeError("stream-sizing-block", "stop", caught: false, $"StreamSizingException{i}");
            }
        });

        points.Should().NotContain(p => p.IsOverflow);
        points.Where(p => (string?)p.Tags["block_type"] == "stream-sizing-block").Should().HaveCount(exceptionTypes);
    }

    [Fact]
    public void Http_server_request_duration_keeps_a_series_per_route()
    {
        const int routes = 1_500;
        var points = Collect(null, "http.server.request.duration", factory =>
        {
            var histogram = factory.Create(AspNetCoreHostingMeter).CreateHistogram<double>("http.server.request.duration", unit: "s");
            for (var i = 0; i < routes; i++)
            {
                histogram.Record(0.01, new KeyValuePair<string, object?>("http.route", $"/stream-sizing/{i}"));
            }
        });

        points.Should().NotContain(p => p.IsOverflow);
        points.Count(p => ((string?)p.Tags.GetValueOrDefault("http.route"))?.StartsWith("/stream-sizing/") == true)
            .Should().Be(routes);
    }

    [Fact]
    public void A_histogram_keeps_the_bucket_boundaries_its_instrument_advises()
    {
        var metricName = $"stream_sizing_histogram_{Guid.NewGuid():N}";
        var points = Collect(null, metricName, factory =>
            PluginMeter(factory)
                .CreateHistogram<double>(metricName, advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 2, 8] })
                .Record(1));

        points.Should().ContainSingle().Which.Bounds.Should().Equal(0.5, 2, 8, double.PositiveInfinity);
    }

    [Fact]
    public void A_plugin_stream_keeps_the_series_an_equally_wide_host_stream_folds_away()
    {
        var series = ReeveMetricStreams.DefaultCardinalityLimit * 2;

        RecordDistinctValues(null, series, PluginMeter).Should().NotContain(p => p.IsOverflow).And.HaveCount(series);
        RecordDistinctValues(null, series).Should().ContainSingle(p => p.IsOverflow);
    }

    [Fact]
    public void An_observation_stream_keeps_a_series_per_workload_past_the_host_default()
    {
        var points = RecordDistinctValues(
            null,
            ReeveMetricStreams.DefaultCardinalityLimit * 2,
            factory => factory.Create(ObservationMetrics.MeterName));

        points.Should().NotContain(p => p.IsOverflow).And.HaveCount(ReeveMetricStreams.DefaultCardinalityLimit * 2);
    }

    [Fact]
    public void Route_match_attempts_keep_a_series_per_route()
    {
        const int routes = 500;
        var points = Collect(null, "aspnetcore.routing.match_attempts", factory =>
        {
            var counter = factory.Create(AspNetCoreRoutingMeter).CreateCounter<long>("aspnetcore.routing.match_attempts");
            for (var i = 0; i < routes; i++)
            {
                counter.Add(1, new KeyValuePair<string, object?>("http.route", $"/stream-sizing/{i}"));
            }
        });

        points.Should().NotContain(p => p.IsOverflow);
        points.Should().HaveCount(routes);
    }

    [Fact]
    public void Plugin_errors_keep_a_series_per_error_type()
    {
        var errorTypes = ReeveMetricStreams.DefaultCardinalityLimit * 2;
        var points = Collect(null, "reeve_plugin_errors_total", factory =>
        {
            var metrics = new DomainMetrics(factory);
            for (var i = 0; i < errorTypes; i++)
            {
                metrics.RecordPluginError("stream-sizing-plugin", $"StreamSizingException{i}");
            }
        });

        points.Should().NotContain(p => p.IsOverflow);
        points.Should().HaveCount(errorTypes);
    }

    [Fact]
    public void Helper_evaluation_metrics_are_collected()
    {
        var points = Collect(null, HelperMetrics.EvaluationsTriggeredTotal, factory =>
            new HelperMetrics(factory).RecordEvaluationTriggered("device"));

        points.Should().Contain(p => (string?)p.Tags.GetValueOrDefault("trigger_source") == "device");
    }

    [Fact]
    public void A_helper_evaluation_dropped_on_queue_overflow_is_exported()
    {
        var points = Collect(null, HelperMetrics.EvaluationDroppedTotal, factory =>
        {
            var queue = new HelperEvaluationQueue(factory, capacity: 1);
            queue.Enqueue(new HelperEvaluationRequest(Guid.NewGuid(), "device", DateTimeOffset.UtcNow));
            queue.Enqueue(new HelperEvaluationRequest(Guid.NewGuid(), "device", DateTimeOffset.UtcNow));
        });

        points.Sum(p => p.Count).Should().Be(1);
    }
}
