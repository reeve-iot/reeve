using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientSettingsTests
{
    [Fact]
    public void The_retry_delay_doubles_from_five_seconds_and_stops_at_sixty()
    {
        var delays = Enumerable.Range(0, 6).Select(PoolClientSettings.Default.RetryDelayFor).ToArray();

        delays.Should().Equal(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(40),
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void A_very_long_run_of_failures_does_not_overflow_the_delay()
    {
        PoolClientSettings.Default.RetryDelayFor(int.MaxValue).Should().Be(TimeSpan.FromSeconds(60));
    }
}
