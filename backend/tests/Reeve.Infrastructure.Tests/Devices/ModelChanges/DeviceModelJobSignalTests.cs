using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelJobSignalTests
{
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IMaintenanceGrain maintenance = Substitute.For<IMaintenanceGrain>();
    private readonly ILogger<DeviceModelJobSignal> logger = Substitute.For<ILogger<DeviceModelJobSignal>>();

    public DeviceModelJobSignalTests()
    {
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
    }

    [Fact]
    public void A_pulse_starts_both_steps()
    {
        Signal(cluster).Pulse();

        maintenance.Received(1).StartNowAsync("device-model-jobs");
        maintenance.Received(1).StartNowAsync("device-redescribe");
    }

    [Fact]
    public void A_pulse_before_the_silo_is_open_does_nothing()
    {
        var pulse = () => Signal(new BackendClusterGate()).Pulse();

        pulse.Should().NotThrow();
        Logged().Should().Be(0);
    }

    [Fact]
    public void A_grain_that_does_not_answer_does_not_fail_the_caller()
    {
        maintenance.StartNowAsync(default!).ThrowsAsyncForAnyArgs(new TimeoutException("gone"));

        var pulse = () => Signal(cluster).Pulse();

        pulse.Should().NotThrow();
        maintenance.ReceivedWithAnyArgs(2).StartNowAsync(default!);
        Logged().Should().Be(2);
    }

    private DeviceModelJobSignal Signal(IBackendCluster backendCluster) => new(backendCluster, logger);

    private int Logged() => logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
}
