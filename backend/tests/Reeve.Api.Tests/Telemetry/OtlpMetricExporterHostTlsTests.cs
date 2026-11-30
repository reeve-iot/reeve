using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Reeve.Api.Telemetry;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Telemetry;

public sealed class OtlpMetricExporterHostTlsTests
{
    private const string MeterName = "reeve.tests.host-tls";

    private static async Task<bool> ExportsAsync(LoopbackTlsServer server, TestCa? listed)
    {
        var values = new Dictionary<string, string?>();
        if (listed is not null)
        {
            values["Tls:TrustedCaCertificates"] = listed.Pem;
        }

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddHttpClient();
        builder.Services.AddHostTlsTrust(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddMeter(MeterName)
            .AddReeveOtlpMetricsExporter($"https://localhost:{server.Port}/v1/metrics"));
        using var app = builder.Build();
        var provider = app.Services.GetRequiredService<MeterProvider>();

        using (var meter = new Meter(MeterName))
        {
            meter.CreateCounter<long>("host_tls_probe").Add(1);
            provider.ForceFlush(10_000);
        }

        return await server.WaitForOutcomeAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task The_metric_exporter_reaches_a_collector_only_when_the_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var trusted = new LoopbackTlsServer(leaf);
        await using var untrusted = new LoopbackTlsServer(leaf);

        (await ExportsAsync(trusted, ca)).Should().BeTrue();
        (await ExportsAsync(untrusted, null)).Should().BeFalse();
    }
}
