using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class ReconnectBackoffTests
{
    [Fact]
    public void Ceiling_DoublesPerAttempt_UntilCapped()
    {
        var backoff = new ReconnectBackoff(
            baseDelay: TimeSpan.FromMilliseconds(500),
            maxDelay: TimeSpan.FromSeconds(30));

        backoff.CeilingFor(0).Should().Be(TimeSpan.FromMilliseconds(500));
        backoff.CeilingFor(1).Should().Be(TimeSpan.FromMilliseconds(1000));
        backoff.CeilingFor(2).Should().Be(TimeSpan.FromMilliseconds(2000));
        backoff.CeilingFor(3).Should().Be(TimeSpan.FromMilliseconds(4000));
        backoff.CeilingFor(6).Should().Be(TimeSpan.FromSeconds(30));
        backoff.CeilingFor(50).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void NextDelay_IsAFullJitterDraw_InZeroToCeiling()
    {
        var maxSample = new ReconnectBackoff(nextUnitSample: () => 1.0);
        var minSample = new ReconnectBackoff(nextUnitSample: () => 0.0);

        maxSample.NextDelay().Should().BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(500));
        minSample.NextDelay().Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void NextDelay_NeverExceedsCeiling_AcrossAttempts_ForAnySample()
    {
        var backoff = new ReconnectBackoff(
            baseDelay: TimeSpan.FromMilliseconds(500),
            maxDelay: TimeSpan.FromSeconds(30),
            nextUnitSample: () => 0.999);

        for (var attempt = 0; attempt < 12; attempt++)
        {
            var ceiling = backoff.CeilingFor(attempt);
            var delay = backoff.NextDelay();
            delay.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
            delay.Should().BeLessThanOrEqualTo(ceiling, "a full-jitter draw is bounded by the attempt's ceiling");
        }
    }

    [Fact]
    public void NextDelay_AdvancesTheAttempt_AndResetReturnsToBase()
    {
        var backoff = new ReconnectBackoff(nextUnitSample: () => 0.5);

        backoff.Attempt.Should().Be(0);
        backoff.NextDelay();
        backoff.NextDelay();
        backoff.Attempt.Should().Be(2);

        backoff.Reset();
        backoff.Attempt.Should().Be(0);
    }

    [Fact]
    public void RandomSampledDelays_StayWithinBounds_OverManyDraws()
    {
        var backoff = new ReconnectBackoff(
            baseDelay: TimeSpan.FromMilliseconds(500),
            maxDelay: TimeSpan.FromSeconds(30));

        for (var i = 0; i < 500; i++)
        {
            var ceiling = backoff.CeilingFor(backoff.Attempt);
            var delay = backoff.NextDelay();
            delay.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
            delay.Should().BeLessThanOrEqualTo(ceiling);
        }
    }

    [Fact]
    public void Constructor_RejectsNonPositiveBase_AndMaxBelowBase()
    {
        var actBadBase = () => new ReconnectBackoff(baseDelay: TimeSpan.Zero);
        var actBadMax = () => new ReconnectBackoff(baseDelay: TimeSpan.FromSeconds(2), maxDelay: TimeSpan.FromSeconds(1));

        actBadBase.Should().Throw<ArgumentOutOfRangeException>();
        actBadMax.Should().Throw<ArgumentOutOfRangeException>();
    }
}
