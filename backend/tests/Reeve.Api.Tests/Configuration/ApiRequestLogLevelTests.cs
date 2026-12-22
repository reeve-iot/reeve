using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Api;
using Serilog.Events;

namespace Reeve.Api.Tests.Configuration;

public sealed class ApiRequestLogLevelTests
{
    [Theory]
    [InlineData("/health/live", 200, false, LogEventLevel.Debug)]
    [InlineData("/health/ready", 503, false, LogEventLevel.Error)]
    [InlineData("/health", 404, false, LogEventLevel.Information)]
    [InlineData("/metrics", 200, false, LogEventLevel.Debug)]
    [InlineData("/metrics", 401, false, LogEventLevel.Information)]
    [InlineData("/api/devices", 200, false, LogEventLevel.Information)]
    [InlineData("/api/devices", 202, false, LogEventLevel.Information)]
    [InlineData("/api/devices", 499, false, LogEventLevel.Information)]
    [InlineData("/api/devices", 500, false, LogEventLevel.Error)]
    [InlineData("/api/devices", 200, true, LogEventLevel.Error)]
    [InlineData("/api/devices", 503, false, LogEventLevel.Error)]
    [InlineData("/api/devices", 503, true, LogEventLevel.Error)]
    public void Request_level_preserves_errors_and_reduces_successful_probes(string path, int statusCode,
        bool hasException, LogEventLevel expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.StatusCode = statusCode;

        var result = ApiRequestLogLevel.GetLevel(context, 0, hasException ? new InvalidOperationException() : null);

        result.Should().Be(expected);
    }

    [Fact]
    public void Cluster_admission_refusal_with_retry_after_is_a_warning()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/devices";
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(LogEventLevel.Warning);
    }

    [Theory]
    [InlineData(502, true, LogEventLevel.Warning)]
    [InlineData(504, true, LogEventLevel.Warning)]
    [InlineData(502, false, LogEventLevel.Error)]
    [InlineData(500, true, LogEventLevel.Error)]
    public void A_device_command_outcome_is_a_warning_and_any_other_5xx_stays_an_error(int statusCode, bool marked, LogEventLevel expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/devices/1/canonical-commands";
        if (marked)
        {
            ApiRequestLogLevel.MarkDeviceOutcome(context);
        }

        context.Response.StatusCode = statusCode;

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(expected);
    }

    [Theory]
    [InlineData(false, false, LogEventLevel.Information)]
    [InlineData(false, true, LogEventLevel.Error)]
    [InlineData(true, true, LogEventLevel.Error)]
    public async Task Readiness_refused_by_a_host_that_starts_or_stops_is_information_and_any_other_cause_stays_an_error(
        bool hostRuns, bool otherCheckFails, LogEventLevel expected)
    {
        var context = await AnsweredAsync("/health/ready", hostRuns, otherCheckFails);

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(expected);
    }

    [Theory]
    [InlineData("/health/details")]
    [InlineData("/api/devices")]
    public async Task Only_the_readiness_endpoint_gets_the_exemption(string path)
    {
        var context = await AnsweredAsync(path);

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(LogEventLevel.Error);
    }

    [Fact]
    public async Task A_readiness_probe_of_a_stopping_host_that_throws_stays_an_error()
    {
        var context = await AnsweredAsync("/health/ready");

        ApiRequestLogLevel.GetLevel(context, 0, new InvalidOperationException()).Should().Be(LogEventLevel.Error);
    }

    [Fact]
    public async Task The_readiness_body_is_still_the_status_text()
    {
        var context = await AnsweredAsync("/health/ready");

        context.Response.Body.Position = 0;
        (await new StreamReader(context.Response.Body).ReadToEndAsync()).Should().Be("Unhealthy");
    }

    private static async Task<DefaultHttpContext> AnsweredAsync(string path, bool hostRuns = false, bool otherCheckFails = false)
    {
        var entries = new Dictionary<string, HealthReportEntry>
        {
            [ReadinessResponse.HostCheck] = new(
                hostRuns ? HealthStatus.Healthy : HealthStatus.Unhealthy, "starting", TimeSpan.Zero, null, null),
            ["other"] = new(otherCheckFails ? HealthStatus.Unhealthy : HealthStatus.Healthy, null, TimeSpan.Zero, null, null),
        };

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Path = path;
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ReadinessResponse.WriteAsync(context, new HealthReport(entries, TimeSpan.Zero));
        return context;
    }
}
