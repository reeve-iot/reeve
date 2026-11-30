using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ScenesAndHistoryApiTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return result;
        foreach (var segment in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = segment.IndexOf('=');
            if (i < 0) { result[Uri.UnescapeDataString(segment)] = string.Empty; continue; }
            result[Uri.UnescapeDataString(segment[..i])] = Uri.UnescapeDataString(segment[(i + 1)..]);
        }
        return result;
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            return responder(request);
        }
    }

    private static (ReeveApiClient client, CapturingHandler handler) BuildClient(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new CapturingHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        var httpClient = new HttpClient(handler);
        var client = new ReeveApiClient(httpClient, new FakeSessionManager());
        return (client, handler);
    }

    [Fact]
    public async Task GetScenesAsync_GETs_api_scenes_and_returns_the_summaries()
    {
        const string body = """
            [
              { "id": "11111111-1111-1111-1111-111111111111", "name": "Movie night", "description": null,
                "icon": null, "color": null, "isEnabled": true, "actionCount": 3, "lastActivatedAtUtc": null,
                "createdAtUtc": "2026-07-01T10:00:00Z", "updatedAtUtc": "2026-07-02T10:00:00Z" }
            ]
            """;
        var (client, handler) = BuildClient(body);

        var scenes = await client.GetScenesAsync();

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/scenes");
        scenes.Should().ContainSingle();
        scenes.Single().Name.Should().Be("Movie night");
        scenes.Single().ActionCount.Should().Be(3);
    }

    [Fact]
    public async Task ActivateSceneAsync_reads_a_skip_reason_this_build_does_not_know_as_a_generic_skip()
    {
        const string body = """
            { "dispatchedActionCount": 1, "skippedActions": [
              { "deviceId": "33333333-3333-3333-3333-333333333333", "capabilityKey": "light.isOn",
                "reason": "SomeReasonAddedLater", "detail": "later" },
              { "deviceId": "44444444-4444-4444-4444-444444444444", "capabilityKey": "light.isOn",
                "reason": "DeviceTimeout", "detail": "no answer" } ] }
            """;
        var (client, _) = BuildClient(body);

        var result = await client.ActivateSceneAsync(Guid.NewGuid());

        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Select(s => s.Reason).Should().Equal(TolerantSkipReasonConverter.Unknown, SkippedSceneActionReason.DeviceTimeout);
    }

    [Fact]
    public async Task ActivateSceneAsync_POSTs_the_activate_route_and_returns_the_activation_result()
    {
        var sceneId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        const string body = """
            { "dispatchedActionCount": 2, "skippedActions": [
              { "deviceId": "33333333-3333-3333-3333-333333333333", "capabilityKey": "light.brightness",
                "reason": "DeviceAccessDenied", "detail": "not allowed" } ] }
            """;
        var (client, handler) = BuildClient(body);

        var result = await client.ActivateSceneAsync(sceneId);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be($"/api/scenes/{sceneId}/activate");
        result.DispatchedActionCount.Should().Be(2);
        result.SkippedActions.Should().ContainSingle()
            .Which.Reason.Should().Be(SkippedSceneActionReason.DeviceAccessDenied);
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_composes_the_time_range_and_limit_into_the_query_string()
    {
        var deviceId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var fromUtc = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var toUtc = new DateTimeOffset(2026, 7, 8, 0, 0, 0, TimeSpan.Zero);
        const string body = """
            { "deviceId": "44444444-4444-4444-4444-444444444444", "fromUtc": "2026-07-01T00:00:00Z",
              "toUtc": "2026-07-08T00:00:00Z", "telemetry": [], "stateEvents": [] }
            """;
        var (client, handler) = BuildClient(body);

        await client.GetDeviceHistoryAsync(deviceId, "temperature", fromUtc: fromUtc, toUtc: toUtc, limit: 500);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        var uri = handler.Requests[0].RequestUri!;
        uri.AbsolutePath.Should().Be($"/api/devices/{deviceId}/history");
        var query = ParseQuery(uri.Query);
        query.Should().ContainKey("metricName").WhoseValue.Should().Be("temperature");
        query.Should().ContainKey("fromUtc").WhoseValue.Should().Be(fromUtc.ToString("O"));
        query.Should().ContainKey("toUtc").WhoseValue.Should().Be(toUtc.ToString("O"));
        query.Should().ContainKey("limit").WhoseValue.Should().Be("500");
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_without_a_range_keeps_the_bare_history_path()
    {
        var deviceId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        const string body = """
            { "deviceId": "55555555-5555-5555-5555-555555555555", "fromUtc": "2026-07-01T00:00:00Z",
              "toUtc": "2026-07-08T00:00:00Z", "telemetry": [], "stateEvents": [] }
            """;
        var (client, handler) = BuildClient(body);

        await client.GetDeviceHistoryAsync(deviceId);

        handler.Requests[0].RequestUri!.PathAndQuery.Should().Be($"/api/devices/{deviceId}/history");
    }

    [Fact]
    public async Task GetChartSeriesAsync_POSTs_the_analytics_chart_endpoint_with_the_full_spanning_window()
    {
        var deviceId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var fromUtc = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var toUtc = fromUtc.AddDays(7);
        const string body = """
            { "fromUtc": "2026-07-01T00:00:00Z", "toUtc": "2026-07-08T00:00:00Z", "bucketInterval": "1 hour",
              "series": [ { "deviceId": "66666666-6666-6666-6666-666666666666", "deviceFriendlyName": "Thermostat",
                "metricName": "temperature", "displayName": "Temperature", "unit": "°C",
                "points": [ { "bucket": "2026-07-01T00:00:00Z", "value": 21.5 },
                            { "bucket": "2026-07-08T00:00:00Z", "value": 22.1 } ] } ] }
            """;
        var (client, handler) = BuildClient(body);

        var chart = await client.GetChartSeriesAsync(deviceId, "temperature", fromUtc, toUtc);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/analytics/chart");
        handler.Requests[0].RequestUri!.AbsolutePath.Should().NotContain("/history");

        var sent = JsonSerializer.Deserialize<HistoricalChartRequest>(handler.Bodies[0]!, WebJson)!;
        sent.FromUtc.Should().Be(fromUtc);
        sent.ToUtc.Should().Be(toUtc);
        (sent.ToUtc - sent.FromUtc).Should().Be(TimeSpan.FromDays(7));
        sent.Series.Should().ContainSingle();
        sent.Series.Single().LogicalDeviceId.Should().Be(deviceId);
        sent.Series.Single().MetricName.Should().Be("temperature");

        chart.BucketInterval.Should().Be("1 hour");
        chart.Series.Should().ContainSingle();
        chart.Series.Single().Points.Should().HaveCount(2);
    }
}
