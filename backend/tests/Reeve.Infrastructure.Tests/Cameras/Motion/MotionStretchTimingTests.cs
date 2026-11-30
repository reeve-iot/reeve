using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionStretchTimingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_live_stretch_is_looked_at_again_when_its_expected_end_comes()
    {
        var delay = MotionStretchTiming.RearmDelay(Now, Now.AddSeconds(5), TimeSpan.FromSeconds(2));

        delay.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_live_stretch_is_looked_at_again_when_its_gate_key_runs_out_if_that_is_later()
    {
        var delay = MotionStretchTiming.RearmDelay(Now, Now.AddSeconds(2), TimeSpan.FromSeconds(4));

        delay.Should().Be(TimeSpan.FromSeconds(4));
    }

    [Theory]
    [InlineData(-3600, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(0, 300)]
    [InlineData(-3600, -5)]
    public void A_stale_score_or_a_skewed_clock_never_re_arms_in_the_past_or_in_a_spin(int endOffsetSeconds, int lifetimeMilliseconds)
    {
        var delay = MotionStretchTiming.RearmDelay(
            Now, Now.AddSeconds(endOffsetSeconds), TimeSpan.FromMilliseconds(lifetimeMilliseconds));

        delay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_failing_close_backs_off_by_doubling_to_a_ceiling()
    {
        var waits = Enumerable.Range(1, 8).Select(MotionStretchTiming.Backoff).ToArray();

        waits.Should().Equal(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(int.MaxValue)]
    public void Backoff_stays_between_its_floor_and_its_ceiling_for_any_count(int failures)
    {
        var wait = MotionStretchTiming.Backoff(failures);

        wait.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void The_stop_reports_the_last_heartbeat_the_index_remembers()
    {
        var lastHeartbeat = Now.AddSeconds(41);

        MotionStretchTiming.LastHeartbeat(lastHeartbeat + CameraMotionReporting.Hold).Should().Be(lastHeartbeat);
    }

    [Fact]
    public void The_probe_leaves_a_stretch_alone_until_its_owner_has_had_time_to_close_it()
    {
        var cutoff = MotionStretchTiming.ProbeCutoff(Now);

        cutoff.Should().BeBefore(Now.AddSeconds(-1));
        cutoff.Should().BeAfter(Now.AddMinutes(-1), "a dead owner's stretch does not wait long for the probe");
    }

    [Fact]
    public void A_gate_key_that_outlives_the_first_heartbeats_hold_shows_a_later_heartbeat()
    {
        var end = MotionStretchTiming.EndImpliedByGateKey(Now, CameraMotionReporting.Hold, Now.AddSeconds(2));

        end.Should().Be(Now + CameraMotionReporting.Hold);
    }

    [Fact]
    public void A_gate_key_never_implies_an_end_beyond_one_hold_from_now()
    {
        var end = MotionStretchTiming.EndImpliedByGateKey(Now, TimeSpan.FromMinutes(1), Now.AddSeconds(2));

        end.Should().Be(Now + CameraMotionReporting.Hold);
    }

    [Theory]
    [InlineData(5900)]
    [InlineData(6000)]
    [InlineData(6200)]
    public void A_gate_key_that_says_no_more_than_the_first_heartbeat_does_not_move_the_end(int expectedEndMilliseconds)
    {
        var end = MotionStretchTiming.EndImpliedByGateKey(Now, CameraMotionReporting.Hold, Now.AddMilliseconds(expectedEndMilliseconds));

        end.Should().BeNull("a difference of network latency is not a heartbeat");
    }

    [Fact]
    public void A_gate_key_with_less_life_than_the_recorded_end_does_not_pull_it_in()
    {
        MotionStretchTiming.EndImpliedByGateKey(Now, TimeSpan.FromSeconds(1), Now.AddSeconds(6)).Should().BeNull();
    }
}
