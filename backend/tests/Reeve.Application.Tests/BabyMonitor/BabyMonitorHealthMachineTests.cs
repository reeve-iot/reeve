using AwesomeAssertions;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;

namespace Reeve.Application.Tests.BabyMonitor;

public sealed class BabyMonitorHealthMachineTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly Guid Camera = Guid.NewGuid();
    private static readonly BabyMonitorHealthTimings Timings = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(75));

    private static BabyMonitorHealthStep Run(BabyMonitorHealthState? state, DateTimeOffset at, BabyMonitorVerdict? availability,
        BabyMonitorVerdict? picture = null, bool live = true, bool stopped = false)
        => BabyMonitorHealthMachine.Run(state, Camera, new(live, stopped, availability, picture), Timings, at);

    private static BabyMonitorHealthState Feed(BabyMonitorHealthState? state, int fromSecond, int toSecond, BabyMonitorVerdict? availability,
        bool live = true, bool stopped = false)
    {
        for (var second = fromSecond; second <= toSecond; second++)
            state = Run(state, T0.AddSeconds(second), availability, live: live, stopped: stopped).State;
        return state!;
    }

    private static BabyMonitorHealthState FailingThrough(int seconds) => Feed(null, 0, seconds, BabyMonitorVerdict.Failing);

    [Fact]
    public void Failing_raises_once_at_sixty_seconds()
    {
        var state = FailingThrough(59);
        state.Availability.Raised.Should().BeFalse();

        var step = Run(state, T0.AddSeconds(60), BabyMonitorVerdict.Failing);

        step.Raised.Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
        Run(step.State, T0.AddSeconds(61), BabyMonitorVerdict.Failing).Raised.Should().BeEmpty();
        Run(step.State, T0.AddSeconds(300), BabyMonitorVerdict.Failing).Raised.Should().BeEmpty();
    }

    [Fact]
    public void Short_recovery_does_not_restart_failing_run()
    {
        var state = Feed(null, 0, 50, BabyMonitorVerdict.Failing);
        state = Feed(state, 51, 60, BabyMonitorVerdict.Ok);

        Run(state, T0.AddSeconds(61), BabyMonitorVerdict.Failing).Raised.Should().ContainSingle();
    }

    [Fact]
    public void Unraised_run_is_discarded_after_thirty_seconds_ok_and_a_fresh_run_needs_sixty()
    {
        var state = Feed(null, 0, 50, BabyMonitorVerdict.Failing);
        state = Feed(state, 51, 81, BabyMonitorVerdict.Ok);
        state = Feed(state, 82, 141, BabyMonitorVerdict.Failing);
        state.Availability.Raised.Should().BeFalse();

        Run(state, T0.AddSeconds(142), BabyMonitorVerdict.Failing).Raised.Should().ContainSingle();
    }

    [Fact]
    public void A_raised_signal_clears_after_thirty_seconds_ok_and_a_later_failure_needs_a_fresh_sixty()
    {
        var state = FailingThrough(60);
        state = Feed(state, 61, 90, BabyMonitorVerdict.Ok);
        state.Availability.Raised.Should().BeTrue();

        var cleared = Run(state, T0.AddSeconds(91), BabyMonitorVerdict.Ok);

        cleared.State.Availability.Raised.Should().BeFalse();
        cleared.Raised.Should().BeEmpty();
        state = Feed(cleared.State, 92, 151, BabyMonitorVerdict.Failing);
        state.Availability.Raised.Should().BeFalse();
        Run(state, T0.AddSeconds(152), BabyMonitorVerdict.Failing).Raised.Should().ContainSingle();
    }

    [Fact]
    public void A_second_raise_after_a_clear_emits_a_second_raise()
    {
        var first = FailingThrough(60);
        first.Availability.Raised.Should().BeTrue();
        var state = Feed(first, 61, 91, BabyMonitorVerdict.Ok);
        state.Availability.Raised.Should().BeFalse();
        state = Feed(state, 92, 151, BabyMonitorVerdict.Failing);
        state.Availability.Raised.Should().BeFalse();

        var step = Run(state, T0.AddSeconds(152), BabyMonitorVerdict.Failing);

        step.Raised.Should().ContainSingle().Which.Should().Be(BabyMonitorReasons.CameraOffline);
        step.State.Availability.Raised.Should().BeTrue();
    }

    [Fact]
    public void Gaps_break_runs_only_when_longer_than_configured_gap()
    {
        var state = Run(null, T0, BabyMonitorVerdict.Failing).State;
        state = Run(state, T0.AddSeconds(9), BabyMonitorVerdict.Failing).State;
        state.Availability.FailingSince.Should().Be(T0);

        state = Run(state, T0.AddSeconds(19), BabyMonitorVerdict.Failing).State;
        state.Availability.FailingSince.Should().Be(T0);

        state = Run(state, T0.AddSeconds(30), BabyMonitorVerdict.Failing).State;
        state.Availability.FailingSince.Should().Be(T0.AddSeconds(30));
    }

    [Fact]
    public void Missing_observation_preserves_raised_reason()
    {
        var state = FailingThrough(60);

        state = Run(state, T0.AddSeconds(61), null).State;

        state.Availability.Raised.Should().BeTrue();
        state.Reasons().Should().Contain(BabyMonitorReasons.CameraOffline);
    }

    [Fact]
    public void Many_ticks_with_no_verdict_neither_clear_a_raised_signal_nor_raise_one()
    {
        var raised = Feed(FailingThrough(60), 61, 160, null);
        raised.Availability.Raised.Should().BeTrue();

        var quiet = Feed(null, 0, 160, null);
        quiet.Availability.Raised.Should().BeFalse();
        quiet.Availability.FailingSince.Should().BeNull();
    }

    [Fact]
    public void Raised_signal_whose_run_a_gap_ended_still_clears_after_thirty_seconds_ok()
    {
        var state = FailingThrough(60);
        state = Feed(state, 75, 104, BabyMonitorVerdict.Ok);
        state.Availability.Raised.Should().BeTrue();

        var cleared = Run(state, T0.AddSeconds(105), BabyMonitorVerdict.Ok);

        cleared.State.Availability.Raised.Should().BeFalse();
        cleared.Raised.Should().BeEmpty();
    }

    [Fact]
    public void A_gap_ends_a_recovering_run_so_recovery_needs_a_fresh_thirty_seconds()
    {
        var state = FailingThrough(60);
        state = Feed(state, 61, 81, BabyMonitorVerdict.Ok);
        state = Feed(state, 92, 121, BabyMonitorVerdict.Ok);
        state.Availability.Raised.Should().BeTrue();

        Run(state, T0.AddSeconds(122), BabyMonitorVerdict.Ok).State.Availability.Raised.Should().BeFalse();
    }

    [Fact]
    public void Session_end_resets_without_a_raise_and_return_starts_a_fresh_run()
    {
        var state = FailingThrough(60);

        var reset = Run(state, T0.AddSeconds(61), BabyMonitorVerdict.Failing, live: false);

        reset.State.Reasons().Should().BeEmpty();
        reset.Raised.Should().BeEmpty();
        state = Feed(reset.State, 62, 121, BabyMonitorVerdict.Failing);
        state.Availability.Raised.Should().BeFalse();
        Run(state, T0.AddSeconds(122), BabyMonitorVerdict.Failing).Raised.Should().ContainSingle();
    }

    [Fact]
    public void Operator_stop_resets_until_it_is_removed()
    {
        var state = FailingThrough(60);

        var reset = Run(state, T0.AddSeconds(61), BabyMonitorVerdict.Failing, stopped: true);

        reset.State.Reasons().Should().BeEmpty();
        reset.Raised.Should().BeEmpty();
        state = Feed(reset.State, 62, 130, BabyMonitorVerdict.Failing, stopped: true);
        state.Reasons().Should().BeEmpty();
        state = Feed(state, 131, 190, BabyMonitorVerdict.Failing);
        state.Availability.Raised.Should().BeFalse();
        Run(state, T0.AddSeconds(191), BabyMonitorVerdict.Failing).Raised.Should().ContainSingle();
    }

    [Fact]
    public void A_stop_that_begins_before_the_raise_prevents_it()
    {
        var state = Feed(null, 0, 59, BabyMonitorVerdict.Failing);

        var step = Run(state, T0.AddSeconds(60), BabyMonitorVerdict.Failing, stopped: true);

        step.Raised.Should().BeEmpty();
        step.State.Reasons().Should().BeEmpty();
    }

    [Fact]
    public void Camera_change_resets_signals_but_same_camera_keeps_them()
    {
        var state = FailingThrough(60);

        Run(state, T0.AddSeconds(61), BabyMonitorVerdict.Failing).State.Availability.Raised.Should().BeTrue();

        var other = BabyMonitorHealthMachine.Run(state, Guid.NewGuid(), new(true, false, BabyMonitorVerdict.Failing, null), Timings, T0.AddSeconds(61));
        other.State.Availability.Raised.Should().BeFalse();
        other.Raised.Should().BeEmpty();
    }

    [Fact]
    public void Picture_gap_is_seventy_five_seconds()
    {
        BabyMonitorHealthState? state = null;
        for (var second = 0; second <= 60; second += 30)
            state = Run(state, T0.AddSeconds(second), null, BabyMonitorVerdict.Failing).State;
        state!.Picture.Raised.Should().BeTrue();

        state = Run(state, T0.AddSeconds(135), null, BabyMonitorVerdict.Failing).State;
        state.Picture.FailingSince.Should().Be(T0);

        state = Run(state, T0.AddSeconds(211), null, BabyMonitorVerdict.Failing).State;
        state.Picture.FailingSince.Should().Be(T0.AddSeconds(211));
    }

    [Fact]
    public void Reasons_are_ordered_and_each_signal_raises_once()
    {
        BabyMonitorHealthState? state = null;
        for (var second = 0; second < 60; second++)
            state = Run(state, T0.AddSeconds(second), BabyMonitorVerdict.Failing, BabyMonitorVerdict.Failing).State;

        var step = Run(state, T0.AddSeconds(60), BabyMonitorVerdict.Failing, BabyMonitorVerdict.Failing);

        step.State.Reasons().Should().Equal(BabyMonitorReasons.CameraOffline, BabyMonitorReasons.NoPicture);
        step.Raised.Should().Equal(BabyMonitorReasons.CameraOffline, BabyMonitorReasons.NoPicture);
        Run(step.State, T0.AddSeconds(61), BabyMonitorVerdict.Failing, BabyMonitorVerdict.Failing).Raised.Should().BeEmpty();
    }

    [Fact]
    public void Interrupted_recovery_requires_a_fresh_thirty_seconds()
    {
        var state = FailingThrough(60);
        state = Feed(state, 61, 80, BabyMonitorVerdict.Ok);
        state = Run(state, T0.AddSeconds(81), BabyMonitorVerdict.Failing).State;
        state = Feed(state, 82, 111, BabyMonitorVerdict.Ok);
        state.Availability.Raised.Should().BeTrue();

        Run(state, T0.AddSeconds(112), BabyMonitorVerdict.Ok).State.Availability.Raised.Should().BeFalse();
    }

    [Fact]
    public void Backwards_time_restarts_failing_run_but_keeps_raised_state()
    {
        var state = FailingThrough(59);
        var back = T0.AddHours(-1);
        state = Run(state, back, BabyMonitorVerdict.Failing).State;
        state.Availability.FailingSince.Should().Be(back);
        for (var second = 1; second <= 59; second++)
            state = Run(state, back.AddSeconds(second), BabyMonitorVerdict.Failing).State;
        state.Availability.Raised.Should().BeFalse();

        var step = Run(state, back.AddSeconds(60), BabyMonitorVerdict.Failing);

        step.Raised.Should().ContainSingle();
        Run(step.State, T0.AddHours(-2), BabyMonitorVerdict.Failing).State.Availability.Raised.Should().BeTrue();
    }
}
