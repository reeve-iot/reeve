using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public class DeviceHubRetryPolicyTests
{
    private static TimeSpan? DelayFor(long previousRetryCount) =>
        new DeviceHubRetryPolicy().NextRetryDelay(
            new RetryContext { PreviousRetryCount = previousRetryCount, ElapsedTime = TimeSpan.Zero });

    [Fact]
    public void FirstAttemptIsImmediate()
    {
        DelayFor(0).Should().Be(TimeSpan.Zero, "a blip should be recovered before the user notices");
    }

    [Fact]
    public void DelaysGrowAcrossTheSchedule()
    {
        var delays = new[] { DelayFor(0), DelayFor(1), DelayFor(2), DelayFor(3), DelayFor(4) };

        delays.Should().BeInAscendingOrder("backing off is what keeps a long outage cheap");
        delays.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(50)]
    [InlineData(5_000)]
    [InlineData(long.MaxValue)]
    public void NeverGivesUp(long attempt)
    {
        DelayFor(attempt).Should().Be(
            DeviceHubRetryPolicy.SteadyStateDelay,
            "returning null would end reconnection for good, and only reopening the app would restore notifications");
    }

    [Fact]
    public void ANonsenseAttemptCountStillYieldsADelay()
    {
        var act = () => DelayFor(-1);

        act.Should().NotThrow();
        DelayFor(-1).Should().Be(DeviceHubRetryPolicy.SteadyStateDelay);
    }

    [Fact]
    public void SteadyStateIsSlowEnoughToBeCheap()
    {
        DeviceHubRetryPolicy.SteadyStateDelay.Should().BeGreaterThanOrEqualTo(
            TimeSpan.FromSeconds(30), "retrying tightly for hours would be the battery cost this feature is accused of");
    }
}
