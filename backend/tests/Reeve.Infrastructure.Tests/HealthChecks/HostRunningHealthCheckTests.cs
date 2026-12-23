using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.HealthChecks;
using Xunit;

namespace Reeve.Infrastructure.Tests.HealthChecks;

public sealed class HostRunningHealthCheckTests : IDisposable
{
    private readonly CancellationTokenSource started = new();
    private readonly CancellationTokenSource stopping = new();

    public void Dispose()
    {
        started.Dispose();
        stopping.Dispose();
    }

    [Theory]
    [InlineData(false, false, HealthStatus.Unhealthy)]
    [InlineData(true, false, HealthStatus.Healthy)]
    [InlineData(true, true, HealthStatus.Unhealthy)]
    [InlineData(false, true, HealthStatus.Unhealthy)]
    public async Task A_host_is_ready_from_the_end_of_its_start_to_the_begin_of_its_stop(bool hasStarted, bool isStopping, HealthStatus expected)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        lifetime.ApplicationStopping.Returns(stopping.Token);
        if (hasStarted) await started.CancelAsync();
        if (isStopping) await stopping.CancelAsync();

        var result = await new HostRunningHealthCheck(lifetime).CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(expected);
    }
}
