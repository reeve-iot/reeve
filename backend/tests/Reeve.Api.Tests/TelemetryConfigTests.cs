using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Reeve.Api.Tests;

public sealed class TelemetryConfigTests
{
    [Fact]
    public void Prometheus_is_disabled_when_not_configured()
    {
        var configuration = new ConfigurationBuilder().Build();

        TelemetryConfig.PrometheusEnabled(configuration).Should().BeFalse();
    }

    [Fact]
    public void Prometheus_endpoint_is_mapped_only_when_enabled()
    {
        using var disabledApp = CreateWebApplication(prometheusEnabled: false);
        using var enabledApp = CreateWebApplication(prometheusEnabled: true);

        MappedRoutes(disabledApp).Should().NotContain("/metrics");
        MappedRoutes(enabledApp).Should().Contain("/metrics");
        enabledApp.Services.GetRequiredService<MeterProvider>().Should().NotBeNull();
    }

    private static WebApplication CreateWebApplication(bool prometheusEnabled)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TelemetryConfig.PrometheusEnabledKey] = prometheusEnabled.ToString(),
        });
        if (prometheusEnabled)
        {
            builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddPrometheusExporter());
        }

        var app = builder.Build();
        TelemetryConfig.MapPrometheusScrapingEndpoint(app, prometheusEnabled);
        return app;
    }

    private static string[] MappedRoutes(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToArray();

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("\t\n", null)]
    [InlineData("http://collector:4318", "http://collector:4318")]
    [InlineData("  http://collector:4318  ", "http://collector:4318")]
    public void NormalizeOtlpEndpoint_collapses_blank_to_null_and_trims_a_real_value(
        string? input,
        string? expected)
    {
        TelemetryConfig.NormalizeOtlpEndpoint(input).Should().Be(expected);
    }

    [Fact]
    public void A_blank_endpoint_never_yields_a_string_that_would_throw_on_new_Uri()
    {
        var normalized = TelemetryConfig.NormalizeOtlpEndpoint("");
        normalized.Should().BeNull();
        var act = () => new System.Uri(normalized ?? "http://localhost:8428/opentelemetry/api/v1/metrics");
        act.Should().NotThrow();
    }
}
