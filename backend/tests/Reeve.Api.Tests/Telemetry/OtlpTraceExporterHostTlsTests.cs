using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Reeve.Api.Telemetry;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Observability;
using Reeve.Application.Abstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Telemetry;

[Collection(TracingCompositionCollection.Name)]
public sealed class OtlpTraceExporterHostTlsTests
{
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
        builder.Services.AddReeveTracing($"https://localhost:{server.Port}/v1/traces", enableRedisInstrumentation: false, new KnownSecretRegistry());
        using var app = builder.Build();
        var provider = app.Services.GetRequiredService<TracerProvider>();

        using (var source = new ActivitySource(WorkflowTelemetryNames.ActivitySource))
        using (source.StartActivity("export-through-host-trust"))
        {
        }

        provider.ForceFlush(10_000);
        return await server.WaitForOutcomeAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task The_trace_exporter_reaches_a_collector_only_when_the_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var trusted = new LoopbackTlsServer(leaf);
        await using var untrusted = new LoopbackTlsServer(leaf);

        (await ExportsAsync(trusted, ca)).Should().BeTrue();
        (await ExportsAsync(untrusted, null)).Should().BeFalse();
    }
}
