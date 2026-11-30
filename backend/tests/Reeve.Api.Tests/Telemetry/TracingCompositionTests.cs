using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Reeve.Api.Telemetry;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Tests.Telemetry;

[CollectionDefinition("Tracing composition", DisableParallelization = true)]
public sealed class TracingCompositionCollection
{
    public const string Name = "Tracing composition";
}

[Collection(TracingCompositionCollection.Name)]
public sealed class TracingCompositionTests
{
    [Fact]
    public async Task No_traces_endpoint_leaves_instrumented_sources_without_listeners()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddReeveTracing(null, enableRedisInstrumentation: false, new KnownSecretRegistry());
        using var app = builder.Build();
        using var sources = new ActivitySourceSet();

        app.Services.GetService<TracerProvider>().Should().BeNull();
        await app.StartAsync();

        foreach (var source in sources.All)
        {
            source.HasListeners().Should().BeFalse(source.Name);
        }
    }

    [Fact]
    public void Configured_traces_endpoint_subscribes_to_instrumented_sources()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddReeveTracing("http://collector:4318", enableRedisInstrumentation: false, new KnownSecretRegistry());
        using var app = builder.Build();
        using var sources = new ActivitySourceSet();
        app.Services.GetRequiredService<TracerProvider>().Should().NotBeNull();

        foreach (var source in sources.All.Where(source => source != sources.Redis))
        {
            source.HasListeners().Should().BeTrue(source.Name);
        }

        sources.Redis.HasListeners().Should().BeFalse();
    }

    [Fact]
    public void Redis_source_is_subscribed_when_redis_instrumentation_is_enabled()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddReeveTracing("http://collector:4318", enableRedisInstrumentation: true, new KnownSecretRegistry());
        using var app = builder.Build();
        using var redisSource = new ActivitySource("OpenTelemetry.Instrumentation.StackExchangeRedis");
        app.Services.GetRequiredService<TracerProvider>().Should().NotBeNull();

        redisSource.HasListeners().Should().BeTrue();
    }

    [Fact]
    public void Exception_listener_preserves_sampling_and_is_disposed_with_the_host_provider()
    {
        var services = new ServiceCollection();
        services.AddReeveTracing("http://collector:4318", enableRedisInstrumentation: false, new KnownSecretRegistry());
        var provider = services.BuildServiceProvider();
        _ = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToArray();
        using var source = new ActivitySource("Npgsql");

        using (var activity = source.StartActivity("db.query"))
        {
            activity.Should().NotBeNull();
            activity!.ActivityTraceFlags.Should().NotHaveFlag(ActivityTraceFlags.Recorded);
        }

        provider.Dispose();
        source.StartActivity("after.dispose").Should().BeNull();
    }

    private sealed class ActivitySourceSet : IDisposable
    {
        public ActivitySourceSet()
        {
            Redis = new ActivitySource("OpenTelemetry.Instrumentation.StackExchangeRedis");
            All =
            [
                new ActivitySource("Microsoft.AspNetCore"),
                new ActivitySource("System.Net.Http"),
                new ActivitySource("OpenTelemetry.Instrumentation.EntityFrameworkCore"),
                new ActivitySource("Npgsql"),
                Redis,
                new ActivitySource(Reeve.Application.Abstractions.WorkflowTelemetryNames.ActivitySource),
            ];
        }

        public ActivitySource Redis { get; }

        public ActivitySource[] All { get; }

        public void Dispose()
        {
            foreach (var source in All)
            {
                source.Dispose();
            }
        }
    }
}
