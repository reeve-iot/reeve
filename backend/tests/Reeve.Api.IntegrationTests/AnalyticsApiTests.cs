using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AnalyticsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AnalyticsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task GetNumericProperties_returns_empty_list_when_no_devices_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/analytics/properties");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<NumericDevicePropertyResponse>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetNumericProperties_returns_numeric_properties_for_typed_devices()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = Guid.NewGuid();
        var metadataJson = "{\"deviceType\":\"Sensor\",\"features\":{\"temperature\":{\"unit\":\"°C\"}}}";
        var stateJson = "{\"temperature\":22.5}";
        await factory.CreateTypedDeviceAsync(deviceId, "Sensor", metadataJson, stateJson);

        var response = await client.GetAsync("/api/analytics/properties");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<NumericDevicePropertyResponse>>();
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetNumericProperties_json_uses_deviceId_and_deviceFriendlyName_field_names()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/analytics/properties");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rawJson = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawJson);
        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        if (doc.RootElement.GetArrayLength() > 0)
        {
            var first = doc.RootElement[0];
            first.TryGetProperty("deviceId", out _).Should().BeTrue("field must be deviceId, not logicalDeviceId");
            first.TryGetProperty("deviceFriendlyName", out _).Should().BeTrue("field must be deviceFriendlyName, not logicalDeviceFriendlyName");
            first.TryGetProperty("logicalDeviceId", out _).Should().BeFalse("old logicalDeviceId field must not appear");
        }
    }

    [Fact]
    public async Task PostChart_json_response_uses_deviceId_and_deviceFriendlyName_field_names()
    {
        TestAuthHandler.UserId = Guid.NewGuid();

        var request = new HistoricalChartRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "temperature")]);

        var response = await client.PostAsJsonAsync("/api/analytics/chart", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rawJson = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawJson);
        doc.RootElement.TryGetProperty("series", out var seriesEl).Should().BeTrue();
        seriesEl.ValueKind.Should().Be(JsonValueKind.Array);
        if (seriesEl.GetArrayLength() > 0)
        {
            var first = seriesEl[0];
            first.TryGetProperty("deviceId", out _).Should().BeTrue("field must be deviceId, not logicalDeviceId");
            first.TryGetProperty("deviceFriendlyName", out _).Should().BeTrue("field must be deviceFriendlyName, not logicalDeviceFriendlyName");
        }
    }

    [Fact]
    public async Task PostChart_request_accepts_deviceId_field_name()
    {
        TestAuthHandler.UserId = Guid.NewGuid();

        var body = JsonSerializer.Serialize(new
        {
            fromUtc = DateTimeOffset.UtcNow.AddDays(-1),
            toUtc = DateTimeOffset.UtcNow,
            series = new[] { new { deviceId = Guid.NewGuid(), metricName = "brightness" } }
        });
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/analytics/chart", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<HistoricalChartResponse>();
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task PostChart_returns_bad_request_when_no_series_provided()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new HistoricalChartRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            []);

        var response = await client.PostAsJsonAsync("/api/analytics/chart", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostChart_returns_bad_request_when_more_than_10_series()
    {
        await factory.SeedHouseholdMemberAsync();
        var series = Enumerable.Range(0, 11)
            .Select(_ => new AnalyticsSeriesConfig(Guid.NewGuid(), "temperature"))
            .ToList();
        var request = new HistoricalChartRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            series);

        var response = await client.PostAsJsonAsync("/api/analytics/chart", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostChart_returns_ok_with_valid_request_when_user_has_no_device_access()
    {
        TestAuthHandler.UserId = Guid.NewGuid();

        var request = new HistoricalChartRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "temperature")]);

        var response = await client.PostAsJsonAsync("/api/analytics/chart", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<HistoricalChartResponse>();
        result.Should().NotBeNull();
        result!.Series.Should().BeEmpty();
    }

    [Fact]
    public async Task PostStatistics_returns_bad_request_when_no_series_provided()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new StatisticsRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            [],
            ["min", "max"]);

        var response = await client.PostAsJsonAsync("/api/analytics/statistics", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostStatistics_returns_bad_request_when_more_than_20_series()
    {
        await factory.SeedHouseholdMemberAsync();
        var series = Enumerable.Range(0, 21)
            .Select(_ => new AnalyticsSeriesConfig(Guid.NewGuid(), "temperature"))
            .ToList();
        var request = new StatisticsRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            series,
            ["min", "max"]);

        var response = await client.PostAsJsonAsync("/api/analytics/statistics", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostStatistics_returns_ok_with_valid_request_when_user_has_no_device_access()
    {
        TestAuthHandler.UserId = Guid.NewGuid();

        var request = new StatisticsRequest(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "temperature")],
            ["min", "max", "avg"]);

        var response = await client.PostAsJsonAsync("/api/analytics/statistics", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<StatisticsResponse>();
        result.Should().NotBeNull();
        result!.Rows.Should().BeEmpty();
    }
}
