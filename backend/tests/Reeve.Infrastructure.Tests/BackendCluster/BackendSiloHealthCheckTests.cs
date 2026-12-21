using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloHealthCheckTests
{
    [Fact]
    public async Task The_check_is_healthy_while_the_silo_is_up_and_degraded_while_it_starts_or_restarts()
    {
        var gate = new BackendClusterGate(new SafeModeState(false, null));
        var check = new BackendSiloHealthCheck(gate);

        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Degraded);
        gate.Up(Substitute.For<IGrainFactory>());
        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
        gate.Restarting("the silo ended on its own");
        var restarting = await check.CheckHealthAsync(new HealthCheckContext());
        restarting.Status.Should().Be(HealthStatus.Degraded);
        restarting.Description.Should().Contain("the silo ended on its own");
    }

    [Fact]
    public async Task In_safe_mode_the_check_says_the_replica_has_no_silo()
    {
        var check = new BackendSiloHealthCheck(new BackendClusterGate(new SafeModeState(true, "Engaged via --safe-mode CLI flag.")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("safe mode").And.Contain("no silo");
    }
}
