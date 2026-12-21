using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloHealthCheckTests
{
    [Fact]
    public async Task The_check_is_degraded_without_a_silo_and_healthy_with_one()
    {
        var gate = new BackendClusterGate();
        var check = new BackendSiloHealthCheck(gate);

        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Degraded);
        gate.Open(Substitute.For<IGrainFactory>());

        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
    }
}
