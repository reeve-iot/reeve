using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Reeve.Api.Telemetry;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Tests.Telemetry;

[Collection(TracingCompositionCollection.Name)]
public sealed class HttpServerTelemetryTests
{
    private const string RequestDuration = "http.server.request.duration";

    private readonly string prefix = $"/telemetry-{Guid.NewGuid():N}";

    private sealed record DurationPoint(string MeterName, IReadOnlyDictionary<string, object?> Tags, long Count)
    {
        public string? Tag(string key) => Tags.GetValueOrDefault(key)?.ToString();
    }

    private sealed class DurationExporter : BaseExporter<Metric>
    {
        public List<DurationPoint> Points { get; private set; } = [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            Points = [];
            foreach (var metric in batch)
            {
                if (metric.Name != RequestDuration)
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

                    Points.Add(new DurationPoint(metric.MeterName, tags, point.GetHistogramCount()));
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class SpanExporter : BaseExporter<Activity>
    {
        public List<Activity> Spans { get; } = [];

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
            {
                Spans.Add(activity);
            }

            return ExportResult.Success;
        }
    }

    private async Task ServeAsync(Action<IServiceCollection> telemetry, params string[] requests)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        telemetry(builder.Services);
        await using var app = builder.Build();
        app.MapGet($"{prefix}/items/{{id}}", (string id) => id);
        app.MapGet($"{prefix}/fail", string () => throw new InvalidOperationException("unhandled"));
        app.MapGet($"{prefix}/unavailable", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using (var client = new HttpClient { BaseAddress = new Uri(address) })
        {
            foreach (var request in requests)
            {
                using var _ = await client.GetAsync(prefix + request);
            }
        }

        await app.StopAsync();
        app.Services.GetService<MeterProvider>()?.ForceFlush();
    }

    private async Task<List<DurationPoint>> RequestDurationsAsync(params string[] requests)
    {
        var exporter = new DurationExporter();
        await ServeAsync(
            services => services.AddOpenTelemetry().WithMetrics(metrics => metrics
                .AddReeveHostMetrics(null)
                .AddReader(new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: Timeout.Infinite))),
            requests);

        return exporter.Points.Where(p => p.Tag("http.route")?.StartsWith(prefix, StringComparison.Ordinal) == true).ToList();
    }

    private async Task<List<Activity>> InboundSpansAsync(params string[] requests)
    {
        var exporter = new SpanExporter();
        await ServeAsync(
            services =>
            {
                services.AddReeveTracing("http://127.0.0.1:9", enableRedisInstrumentation: false, new KnownSecretRegistry());
                services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(new SimpleActivityExportProcessor(exporter)));
            },
            requests);

        return exporter.Spans
            .Where(s => s.Source.Name == "Microsoft.AspNetCore"
                && s.GetTagItem("url.path") is string path
                && path.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
    }

    [Fact]
    public async Task Every_request_is_counted_once_in_a_single_duration_stream_per_route_template()
    {
        var points = await RequestDurationsAsync("/items/1", "/items/2", "/items/3", "/fail", "/unavailable");

        points.Select(p => p.MeterName).Distinct().Should().ContainSingle();
        points.Sum(p => p.Count).Should().Be(5);
        points.Should().ContainSingle(p => p.Tag("http.route") == $"{prefix}/items/{{id}}")
            .Which.Count.Should().Be(3);
    }

    [Fact]
    public async Task Request_duration_carries_the_labels_dashboards_and_alerts_group_by()
    {
        var points = await RequestDurationsAsync("/items/1", "/unavailable");

        points.Should().HaveCount(2).And.OnlyContain(p =>
            p.Tag("http.request.method") == "GET"
            && p.Tags.ContainsKey("http.response.status_code")
            && p.Tags.ContainsKey("http.route"));
    }

    [Fact]
    public async Task Only_a_server_error_adds_an_error_type_series_and_it_names_the_failure_class()
    {
        var points = await RequestDurationsAsync("/items/1", "/fail", "/unavailable");

        points.Single(p => p.Tag("http.route") == $"{prefix}/items/{{id}}").Tags.Should().NotContainKey("error.type");
        points.Single(p => p.Tag("http.route") == $"{prefix}/fail").Tag("error.type")
            .Should().Be(typeof(InvalidOperationException).FullName);
        points.Single(p => p.Tag("http.route") == $"{prefix}/unavailable").Tag("error.type").Should().Be("503");
    }

    [Fact]
    public async Task An_inbound_span_redacts_every_query_value_and_keeps_the_keys()
    {
        var spans = await InboundSpansAsync("/items/1?api_key=s3cr3t-value&state=private-state");

        var query = spans.Should().ContainSingle().Which.GetTagItem("url.query").Should().BeOfType<string>().Subject;
        query.Should().Contain("api_key").And.Contain("state");
        query.Should().NotContain("s3cr3t-value").And.NotContain("private-state");
    }

    [Fact]
    public async Task An_inbound_span_carries_each_tag_once()
    {
        var spans = await InboundSpansAsync("/items/1?state=x", "/fail", "/unavailable");

        spans.Should().HaveCount(3);
        foreach (var span in spans)
        {
            span.TagObjects.GroupBy(tag => tag.Key, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .Should().BeEmpty(span.DisplayName);
        }

        spans.Where(s => s.Status == ActivityStatusCode.Error).Select(s => s.GetTagItem("error.type"))
            .Should().BeEquivalentTo([typeof(InvalidOperationException).FullName, "503"]);
    }
}
