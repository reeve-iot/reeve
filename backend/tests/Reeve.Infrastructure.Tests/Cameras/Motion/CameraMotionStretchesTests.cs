using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraMotionStretchesTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);

    private readonly CameraMotionStretches stretches = new();

    [Fact]
    public void A_run_of_heartbeats_gives_one_start_at_the_observed_time_and_one_stop_at_the_last_heartbeat_with_the_same_id()
    {
        var started = stretches.Heartbeat(Start.AddSeconds(-1), Start);
        for (var second = 2; second <= 20; second += 2)
        {
            stretches.CloseLapsed(Start.AddSeconds(second)).Should().BeNull();
            stretches.Heartbeat(Start.AddSeconds(second), Start.AddSeconds(second)).Should().BeNull();
        }

        var end = Start.AddSeconds(20) + CameraMotionReporting.Hold;
        stretches.CloseLapsed(end.AddMilliseconds(-1)).Should().BeNull();
        var stopped = stretches.CloseLapsed(end);

        started.Should().Be(new MotionEdge(started!.Value.StretchId, Started: true, Start.AddSeconds(-1)));
        stopped.Should().Be(new MotionEdge(started.Value.StretchId, Started: false, Start.AddSeconds(20)));
        stretches.CloseLapsed(end.AddSeconds(1)).Should().BeNull();
        stretches.EndsAt.Should().BeNull();
    }

    [Fact]
    public void Motion_after_a_closed_stretch_starts_one_with_a_new_id()
    {
        var first = stretches.Heartbeat(Start, Start);
        stretches.CloseLapsed(Start.AddSeconds(6));

        var second = stretches.Heartbeat(Start.AddSeconds(7), Start.AddSeconds(7));

        second!.Value.Started.Should().BeTrue();
        second.Value.StretchId.Should().NotBe(first!.Value.StretchId);
    }

    [Fact]
    public void Motion_is_counted_until_the_hold_after_the_last_heartbeat_is_over()
    {
        stretches.IsCounted(Start).Should().BeFalse();
        stretches.Heartbeat(Start, Start);

        stretches.IsCounted(Start.AddSeconds(5)).Should().BeTrue();
        stretches.IsCounted(Start.AddSeconds(6)).Should().BeFalse();
    }

    [Fact]
    public void Motion_that_starts_after_a_camera_move_is_neither_announced_nor_counted_and_stays_so_until_it_pauses()
    {
        stretches.Moved(Start, Quiet, Start);

        for (var second = 1; second <= 21; second += 2)
        {
            stretches.CloseLapsed(Start.AddSeconds(second)).Should().BeNull();
            stretches.Heartbeat(Start.AddSeconds(second), Start.AddSeconds(second)).Should().BeNull();
            stretches.IsCounted(Start.AddSeconds(second)).Should().BeFalse();
        }

        stretches.CloseLapsed(Start.AddSeconds(27)).Should().BeNull("a masked stretch publishes neither edge");
        stretches.Heartbeat(Start.AddSeconds(28), Start.AddSeconds(28))!.Value.Started.Should().BeTrue();
    }

    [Fact]
    public void A_camera_move_does_not_mask_motion_that_already_runs()
    {
        stretches.Heartbeat(Start, Start);
        stretches.Moved(Start.AddSeconds(1), Quiet, Start.AddSeconds(1));

        stretches.Heartbeat(Start.AddSeconds(2), Start.AddSeconds(2)).Should().BeNull();

        stretches.IsCounted(Start.AddSeconds(3)).Should().BeTrue();
    }

    [Fact]
    public void A_second_move_extends_the_quiet_window_and_keeps_its_beginning()
    {
        stretches.Moved(Start, Quiet, Start);
        stretches.Moved(Start.AddSeconds(8), Quiet, Start.AddSeconds(8));

        stretches.Heartbeat(Start.AddSeconds(5), Start.AddSeconds(9)).Should().BeNull();
        stretches.EndsAt.Should().NotBeNull();
        stretches.CloseLapsed(Start.AddSeconds(15)).Should().BeNull();
        stretches.Heartbeat(Start.AddSeconds(17), Start.AddSeconds(17)).Should().BeNull();
        stretches.IsCounted(Start.AddSeconds(17)).Should().BeFalse();
    }

    [Fact]
    public void A_move_reported_as_later_than_now_begins_its_window_now()
    {
        stretches.Moved(Start.AddSeconds(5), Quiet, Start);

        stretches.Heartbeat(Start.AddSeconds(1), Start.AddSeconds(1)).Should().BeNull();
    }

    [Fact]
    public void A_heartbeat_older_than_the_hold_neither_starts_nor_extends_a_stretch()
    {
        stretches.Heartbeat(Start.AddSeconds(-7), Start).Should().BeNull();
        stretches.EndsAt.Should().BeNull();

        stretches.Heartbeat(Start, Start);
        stretches.Heartbeat(Start.AddSeconds(-4), Start.AddSeconds(4)).Should().BeNull();

        stretches.EndsAt.Should().Be(Start + CameraMotionReporting.Hold);
    }
}
