using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionGateDecisionTests
{
    private static readonly DateTimeOffset Arrival = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private static PtzQuietWindow Window(double fromSeconds, double untilSeconds) =>
        new(Arrival.AddSeconds(fromSeconds), Arrival.AddSeconds(untilSeconds));

    private static HeartbeatDecision Decide(
        DateTimeOffset? observed = null,
        PtzQuietWindow? window = null,
        MotionStretchMode? existing = null,
        bool isCamera = true,
        DateTimeOffset? arrival = null) =>
        MotionGateDecision.Decide(isCamera, observed, arrival ?? Arrival, window, existing);

    [Fact]
    public void No_stretch_and_no_window_starts_a_counted_stretch()
    {
        Decide(Arrival).Should().Be(HeartbeatDecision.StartCounted);
    }

    [Fact]
    public void No_stretch_and_an_observed_time_inside_the_window_starts_a_masked_stretch()
    {
        Decide(Arrival, Window(-2, 8)).Should().Be(HeartbeatDecision.StartMasked);
    }

    [Fact]
    public void The_window_is_closed_at_its_start_and_open_at_its_end()
    {
        Decide(Arrival, Window(0, 5)).Should().Be(HeartbeatDecision.StartMasked, "quiet_from <= t");
        Decide(Arrival, Window(-5, 0)).Should().Be(HeartbeatDecision.StartCounted, "t < quiet_until");
    }

    [Fact]
    public void An_onset_observed_before_the_window_opened_counts_though_it_arrives_inside_the_window()
    {
        Decide(Arrival.AddSeconds(-3), Window(-1, 9)).Should().Be(HeartbeatDecision.StartCounted);
    }

    [Fact]
    public void An_observed_time_inside_a_window_that_ended_less_than_a_hold_ago_is_masked()
    {
        var ended = Window(-8, -2);

        Decide(Arrival.AddSeconds(-3), ended).Should().Be(HeartbeatDecision.StartMasked);
        Decide(Arrival, ended).Should().Be(HeartbeatDecision.StartCounted, "an observation after the window is not in it");
    }

    [Fact]
    public void A_counted_stretch_keeps_counting_when_a_window_opens_over_it()
    {
        Decide(Arrival, Window(-1, 9), MotionStretchMode.Counted).Should().Be(HeartbeatDecision.ExtendCounted);
    }

    [Fact]
    public void A_masked_stretch_stays_masked_after_the_window_has_passed()
    {
        Decide(Arrival, Window(-20, -10), MotionStretchMode.Masked).Should().Be(HeartbeatDecision.ExtendMasked);
        Decide(Arrival, window: null, MotionStretchMode.Masked).Should().Be(HeartbeatDecision.ExtendMasked);
    }

    [Fact]
    public void A_heartbeat_older_than_the_hold_is_dropped_and_one_exactly_a_hold_old_is_not()
    {
        Decide(Arrival.AddSeconds(-6).AddMilliseconds(-1)).Should().Be(HeartbeatDecision.Drop);
        Decide(Arrival.AddSeconds(-6).AddMilliseconds(-1), existing: MotionStretchMode.Counted)
            .Should().Be(HeartbeatDecision.Drop, "an old heartbeat must not extend a live stretch either");
        Decide(Arrival.AddSeconds(-6)).Should().Be(HeartbeatDecision.StartCounted);
    }

    [Fact]
    public void A_future_dated_heartbeat_is_judged_as_if_it_had_arrived_now()
    {
        Decide(Arrival.AddSeconds(3), Window(-1, 1)).Should().Be(HeartbeatDecision.StartMasked);
        MotionGateDecision.ObservedAt(Arrival.AddSeconds(3), Arrival).Should().Be(Arrival);
    }

    [Fact]
    public void A_heartbeat_without_an_observed_time_is_taken_at_its_arrival()
    {
        Decide(observed: null, window: Window(-1, 9)).Should().Be(HeartbeatDecision.StartMasked);
        MotionGateDecision.ObservedAt(null, Arrival).Should().Be(Arrival);
    }

    [Fact]
    public void A_heartbeat_five_seconds_behind_its_arrival_still_extends_the_stretch()
    {
        var lagging = Arrival.AddSeconds(-5);

        Decide(lagging, existing: MotionStretchMode.Counted).Should().Be(HeartbeatDecision.ExtendCounted);
        MotionGateDecision.ObservedAt(lagging, Arrival).Should().Be(lagging, "the onset is when the source saw it");
    }

    [Fact]
    public void A_device_that_is_not_a_camera_is_dropped()
    {
        Decide(Arrival, isCamera: false).Should().Be(HeartbeatDecision.Drop);
        Decide(Arrival, existing: MotionStretchMode.Counted, isCamera: false).Should().Be(HeartbeatDecision.Drop);
    }
}
