using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Api;
using Reeve.Infrastructure.HealthChecks;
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
        context.Response.Headers["Retry-After"] = "1";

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
    [InlineData("Starting", false, false, LogEventLevel.Information)]
    [InlineData("Loading", false, false, LogEventLevel.Information)]
    [InlineData("CatchingUp", false, false, LogEventLevel.Information)]
    [InlineData("Draining", false, false, LogEventLevel.Information)]
    [InlineData("Exited", false, false, LogEventLevel.Information)]
    [InlineData("Starting", true, false, LogEventLevel.Error)]
    [InlineData("Draining", false, true, LogEventLevel.Error)]
    [InlineData("Fencing", false, false, LogEventLevel.Error)]
    [InlineData("Serving", false, false, LogEventLevel.Error)]
    [InlineData("Serving", true, false, LogEventLevel.Error)]
    public async Task Readiness_refused_for_a_boot_or_stop_phase_alone_is_information_and_any_real_cause_stays_an_error(
        string phase, bool withReason, bool otherCheckFails, LogEventLevel expected)
    {
        var context = await AnsweredAsync("/health/ready", phase, withReason, otherCheckFails);

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(expected);
    }

    [Theory]
    [InlineData("Serving", false, false, false, LogEventLevel.Information)]
    [InlineData("Serving", false, true, false, LogEventLevel.Error)]
    [InlineData("Serving", true, false, false, LogEventLevel.Error)]
    [InlineData("Fencing", false, false, false, LogEventLevel.Error)]
    [InlineData("Starting", false, false, false, LogEventLevel.Information)]
    [InlineData("Serving", false, false, true, LogEventLevel.Error)]
    public async Task Readiness_refused_by_safe_mode_alone_is_information_and_any_other_cause_stays_an_error(
        string phase, bool withReason, bool otherCheckFails, bool safeModeHealthy, LogEventLevel expected)
    {
        var context = await AnsweredAsync("/health/ready", phase, withReason, otherCheckFails, safeMode: !safeModeHealthy);

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(expected);
    }

    [Theory]
    [InlineData("/health/details")]
    [InlineData("/api/devices")]
    public async Task Only_the_readiness_endpoint_gets_the_phase_exemption(string path)
    {
        var context = await AnsweredAsync(path, "Draining", false, false);

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(LogEventLevel.Error);
    }

    [Theory]
    [InlineData(false, false, LogEventLevel.Information)]
    [InlineData(true, false, LogEventLevel.Error)]
    [InlineData(false, true, LogEventLevel.Error)]
    public void Details_refused_by_safe_mode_alone_is_information_and_any_other_unhealthy_check_stays_an_error(
        bool otherUnhealthy, bool safeModeHealthy, LogEventLevel expected)
    {
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["postgresql"] = new(otherUnhealthy ? HealthStatus.Unhealthy : HealthStatus.Healthy, null, TimeSpan.Zero, null, null),
            ["redis"] = new(HealthStatus.Degraded, null, TimeSpan.Zero, null, null),
            [SafeModeReadinessCheck.Name] = new(safeModeHealthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, null, TimeSpan.Zero, null, null),
        };
        var context = new DefaultHttpContext();
        context.Request.Path = "/health/details";
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        ReadinessResponse.MarkDetails(context, new HealthReport(entries, TimeSpan.Zero));

        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(expected);
    }

    [Fact]
    public async Task A_draining_readiness_probe_that_throws_stays_an_error()
    {
        var context = await AnsweredAsync("/health/ready", "Draining", false, false);

        ApiRequestLogLevel.GetLevel(context, 0, new InvalidOperationException()).Should().Be(LogEventLevel.Error);
    }

    [Fact]
    public async Task The_readiness_body_is_still_the_status_text()
    {
        var context = await AnsweredAsync("/health/ready", "Draining", false, false);

        context.Response.Body.Position = 0;
        (await new StreamReader(context.Response.Body).ReadToEndAsync()).Should().Be("Unhealthy");
    }

    private static async Task<DefaultHttpContext> AnsweredAsync(
        string path, string phase, bool withReason, bool otherCheckFails, bool safeMode = false)
    {
        var data = new Dictionary<string, object> { ["phase"] = phase };
        if (withReason)
        {
            data["joining.refused"] = "the join was refused";
        }

        var entries = new Dictionary<string, HealthReportEntry>
        {
            [ReadinessResponse.ClusterCheck] = new(
                phase == "Serving" && !withReason ? HealthStatus.Healthy : HealthStatus.Unhealthy, "Not ready", TimeSpan.Zero, null, data),
            ["postgresql"] = new(otherCheckFails ? HealthStatus.Unhealthy : HealthStatus.Healthy, null, TimeSpan.Zero, null, null),
        };
        if (safeMode)
        {
            entries[SafeModeReadinessCheck.Name] = new(HealthStatus.Unhealthy, "safe mode", TimeSpan.Zero, null, null);
        }

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Path = path;
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ReadinessResponse.WriteAsync(context, new HealthReport(entries, TimeSpan.Zero));
        return context;
    }
}
