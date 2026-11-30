using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Api.Tests.Health;

public sealed class HealthDetailsResponseTests
{
    private const string Reason = "boot failed: vault at 10.0.0.7 refused the token";
    private const string Description = "redis cluster node 10.0.0.9:6379 unreachable";
    private const string ExceptionText = "StackExchange.Redis.RedisConnectionException";
    private const string DataValue = "tenant-secret-data";

    private static readonly DateTimeOffset ScannedAt = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static HealthReport Report() => new(
        new Dictionary<string, HealthReportEntry>
        {
            ["postgresql"] = new(HealthStatus.Healthy, "PostgreSQL connection established.", TimeSpan.FromMilliseconds(3), null, null),
            ["redis"] = new(
                HealthStatus.Degraded,
                Description,
                TimeSpan.FromMilliseconds(9),
                new InvalidOperationException(ExceptionText),
                new Dictionary<string, object> { ["detail"] = DataValue }),
        },
        TimeSpan.FromMilliseconds(12));

    private static string Json(object response) =>
        JsonSerializer.Serialize(response, response.GetType(), JsonSerializerOptions.Web);

    [Fact]
    public void Caller_without_detail_access_gets_status_and_check_names_only()
    {
        var response = HealthDetailsResponse.ForCaller(Report(), mayViewDetail: false, safeMode: true, Reason, 7, ScannedAt);

        var json = Json(response);
        json.Should().NotContain(Reason).And.NotContain(Description).And.NotContain(ExceptionText).And.NotContain(DataValue);
        json.Should().NotContainEquivalentOf("safeModeReason").And.NotContainEquivalentOf("unresolvedSecret");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("status").GetString().Should().Be("Degraded");
        root.GetProperty("safeMode").GetBoolean().Should().BeTrue();
        var checks = root.GetProperty("checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString());
        checks.Should().BeEquivalentTo(new Dictionary<string, string?> { ["postgresql"] = "Healthy", ["redis"] = "Degraded" });
    }

    [Fact]
    public void Caller_with_detail_access_gets_reason_count_and_descriptions()
    {
        var response = HealthDetailsResponse.ForCaller(Report(), mayViewDetail: true, safeMode: true, Reason, 7, ScannedAt);

        using var document = JsonDocument.Parse(Json(response));
        var root = document.RootElement;
        root.GetProperty("safeModeReason").GetString().Should().Be(Reason);
        root.GetProperty("unresolvedSecretReferenceCount").GetInt32().Should().Be(7);
        root.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "redis")
            .GetProperty("description").GetString().Should().Be(Description);
    }

    [Fact]
    public void Detailed_answer_keeps_a_null_count_when_the_secret_scan_failed()
    {
        var response = HealthDetailsResponse.ForCaller(Report(), mayViewDetail: true, safeMode: false, null, null, null);

        using var document = JsonDocument.Parse(Json(response));
        document.RootElement.GetProperty("unresolvedSecretReferenceCount").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
