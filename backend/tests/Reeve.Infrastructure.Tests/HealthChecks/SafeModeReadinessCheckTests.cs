using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.HealthChecks;

namespace Reeve.Infrastructure.Tests.HealthChecks;

public sealed class SafeModeReadinessCheckTests
{
    [Fact]
    public async Task Safe_mode_fails_readiness_and_the_unfiltered_report_but_not_liveness()
    {
        await using var provider = Host(new SafeModeState(true, "operator flag"));
        var health = provider.GetRequiredService<HealthCheckService>();

        var ready = await health.CheckHealthAsync(entry => entry.Tags.Contains("ready"));
        var live = await health.CheckHealthAsync(entry => entry.Tags.Contains("live"));
        var details = await health.CheckHealthAsync();

        ready.Status.Should().Be(HealthStatus.Unhealthy);
        ready.Entries[SafeModeReadinessCheck.Name].Data["reason"].Should().Be("operator flag");
        live.Status.Should().Be(HealthStatus.Healthy);
        details.Status.Should().Be(HealthStatus.Unhealthy, "the unfiltered report answers 503 in safe mode");
    }

    [Fact]
    public async Task A_replica_outside_safe_mode_stays_ready()
    {
        await using var provider = Host(new SafeModeState(false, null));

        var ready = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(entry => entry.Tags.Contains("ready"));

        ready.Status.Should().Be(HealthStatus.Healthy);
        ready.Entries.Should().ContainKey(SafeModeReadinessCheck.Name);
    }

    private static ServiceProvider Host(ISafeModeState state)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(state);
        services.AddHealthChecks()
            .AddSafeModeReadiness()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
        return services.BuildServiceProvider();
    }
}
