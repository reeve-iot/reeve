using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReaderScheduleTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private readonly StepClock _clock = new();

    [Fact]
    public void The_first_round_is_a_full_one_in_every_mode()
    {
        foreach (var mode in Enum.GetValues<ObservationReaderMode>())
            Schedule(mode).Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.Full, "mode {0}", mode);
    }

    [Fact]
    public void A_polling_loop_drops_hints_and_reads_everything_every_poll_interval()
    {
        var schedule = Started(ObservationReaderMode.Polling);

        schedule.Subscribes.Should().BeFalse();
        schedule.Hint(A).Should().BeFalse("nothing listens for hints in polling mode");
        schedule.Sleep().Should().Be(Poll);
        _clock.Advance(Poll);
        schedule.Next(ObservationWake.Timer).Should().Be(Full(ObservationReaderSchedule.TimerCause));
    }

    [Fact]
    public void A_slow_full_round_still_leaves_the_whole_interval_to_sleep_after_it()
    {
        var schedule = Schedule(ObservationReaderMode.Polling);
        var plan = schedule.Next(ObservationWake.Timer);
        _clock.Advance(Poll * 2);
        Succeeded(schedule, plan);

        schedule.Sleep().Should().Be(Poll, "a slow round still leaves Redis a whole interval of rest after it");
    }

    [Fact]
    public void A_hint_wakes_a_dirty_round_of_the_hinted_instances_only_once_each()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);

        schedule.Hint(A).Should().BeTrue();
        schedule.Hint(B).Should().BeTrue();
        schedule.Hint(A).Should().BeTrue();
        var plan = schedule.Next(ObservationWake.Signal);

        plan.Kind.Should().Be(ObservationRoundKind.Dirty);
        plan.Cause.Should().Be(ObservationReaderSchedule.HintCause);
        plan.Instances.Should().BeEquivalentTo([A, B]);
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None, "the dirty set was taken");
    }

    [Fact]
    public void A_wake_with_nothing_hinted_and_nothing_due_reads_nothing() =>
        Started(ObservationReaderMode.Interrupt).Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None);

    [Fact]
    public void A_successful_dirty_round_leaves_the_full_round_deadline_where_it_was()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        _clock.Advance(TimeSpan.FromSeconds(2));
        schedule.Hint(A);
        var plan = schedule.Next(ObservationWake.Signal);
        plan.Kind.Should().Be(ObservationRoundKind.Dirty);
        Succeeded(schedule, plan);

        schedule.Sleep().Should().Be(TimeSpan.FromSeconds(3), "three of the five seconds are left, whatever the hint did");
    }

    [Fact]
    public void A_steady_run_of_hints_cannot_postpone_the_full_round()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        var kinds = new List<ObservationRoundKind>();
        for (var second = 1; second <= 6; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            schedule.Hint(A);
            var plan = schedule.Next(ObservationWake.Signal);
            Succeeded(schedule, plan);
            kinds.Add(plan.Kind);
        }

        kinds.Should().Equal(ObservationRoundKind.Dirty, ObservationRoundKind.Dirty, ObservationRoundKind.Dirty,
            ObservationRoundKind.Dirty, ObservationRoundKind.Full, ObservationRoundKind.Dirty);
    }

    [Fact]
    public void A_requested_full_round_wins_over_what_was_hinted_and_takes_it_along()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        schedule.Hint(A);
        schedule.RequestFull();

        schedule.Next(ObservationWake.Signal).Should().Be(Full(ObservationReaderSchedule.RequestedCause));
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None, "the full round read A too");
    }

    [Fact]
    public void A_timer_wake_outside_a_backoff_is_always_a_full_round() =>
        Started(ObservationReaderMode.Interrupt).Next(ObservationWake.Timer)
            .Should().Be(Full(ObservationReaderSchedule.TimerCause));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_full_reply_outside_a_backoff_asks_for_a_full_round_at_once(bool dirty)
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        schedule.Completed(dirty ? ObservationRoundKind.Dirty : ObservationRoundKind.Full, succeeded: true, delivered: true,
            fullReply: true);

        schedule.Sleep().Should().Be(TimeSpan.Zero);
        schedule.Next(ObservationWake.Signal).Should().Be(Full(ObservationReaderSchedule.FullReplyCause));
        schedule.Sleep().Should().Be(Idle, "the full-reply round, once taken, is not asked for again");
    }

    [Fact]
    public void A_failed_full_round_owes_a_full_retry_one_poll_interval_later()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));

        schedule.Sleep().Should().Be(Poll);
        schedule.Next(ObservationWake.Timer).Kind.Should().Be(ObservationRoundKind.None, "the retry is not yet due");
        _clock.Advance(Poll);
        schedule.Next(ObservationWake.Timer).Should().Be(Full(ObservationReaderSchedule.RetryCause));
    }

    [Fact]
    public void A_backoff_sleeps_only_what_is_left_of_it_and_runs_nothing_before_it_ends()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        _clock.Advance(Poll / 2);

        schedule.Sleep().Should().Be(Poll / 2);
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None);
        _clock.Advance(Poll / 2);
        schedule.Next(ObservationWake.Signal).Should().Be(Full(ObservationReaderSchedule.RetryCause));
    }

    [Fact]
    public void A_failed_dirty_round_owes_a_full_retry()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        schedule.Hint(A);
        Failed(schedule, schedule.Next(ObservationWake.Signal));

        schedule.Sleep().Should().Be(Poll);
        _clock.Advance(Poll);
        schedule.Next(ObservationWake.Signal).Should().Be(Full(ObservationReaderSchedule.RetryCause),
            "what the dirty round could not read, and what it never tried, is read by a full round");
    }

    [Fact]
    public void The_backoff_doubles_with_every_failed_retry_up_to_its_cap()
    {
        var schedule = Started(ObservationReaderMode.Polling);
        var waits = new List<TimeSpan>();
        var plan = schedule.Next(ObservationWake.Timer);
        for (var failure = 0; failure < 7; failure++)
        {
            Failed(schedule, plan);
            waits.Add(schedule.Sleep());
            _clock.Advance(waits[^1]);
            plan = schedule.Next(ObservationWake.Timer);
            plan.Should().Be(Full(ObservationReaderSchedule.RetryCause), "failure {0} owes a retry", failure);
        }

        waits.Should().Equal(Poll, Poll * 2, Poll * 4, Poll * 8, Poll * 16, ObservationReaderSchedule.MaxBackoff,
            ObservationReaderSchedule.MaxBackoff);
    }

    [Fact]
    public void A_successful_retry_ends_the_backoff_and_the_next_full_round_is_one_interval_after_it()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        Failed(schedule, RetryAfter(schedule, Poll));
        Succeeded(schedule, RetryAfter(schedule, Poll * 2));

        schedule.Sleep().Should().Be(Idle);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        schedule.Sleep().Should().Be(Poll, "a success started the backoff over");
    }

    [Fact]
    public void A_successful_dirty_round_does_not_end_a_backoff()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        schedule.Completed(ObservationRoundKind.Dirty, succeeded: true, delivered: true, fullReply: false);

        schedule.Sleep().Should().Be(Poll, "the retry still stands");
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None);
    }

    [Fact]
    public void A_full_reply_during_a_backoff_asks_for_nothing_the_retry_does_not_already_read()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        schedule.Completed(ObservationRoundKind.Dirty, succeeded: true, delivered: true, fullReply: true);

        schedule.Sleep().Should().Be(Poll);
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None);
    }

    [Fact]
    public void A_hint_storm_during_and_after_a_backoff_runs_nothing_before_the_retry_and_the_retry_on_time()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        var step = TimeSpan.FromMilliseconds(10);
        for (var at = TimeSpan.Zero; at < Poll; at += step)
        {
            schedule.Hint(A).Should().BeFalse("a hint during a backoff wakes nothing, at {0}", at);
            schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None, "at {0}", at);
            _clock.Advance(step);
        }

        schedule.Hint(A);
        var retry = schedule.Next(ObservationWake.Signal);
        retry.Should().Be(Full(ObservationReaderSchedule.RetryCause),
            "a hint after the retry time runs the retry, not a round of the hinted instance");
        Succeeded(schedule, retry);
        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None, "the retry took every hint along");
    }

    [Fact]
    public void A_requested_full_round_runs_at_once_during_a_backoff()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        Failed(schedule, schedule.Next(ObservationWake.Timer));
        schedule.RequestFull();

        schedule.Next(ObservationWake.Signal).Should().Be(Full(ObservationReaderSchedule.RequestedCause));
    }

    [Fact]
    public void An_interrupt_loop_never_goes_busy()
    {
        var schedule = Started(ObservationReaderMode.Interrupt);
        schedule.Completed(ObservationRoundKind.Full, succeeded: true, delivered: true, fullReply: false);

        schedule.Busy.Should().BeFalse();
        schedule.Sleep().Should().Be(Idle);
        schedule.Hint(A).Should().BeTrue();
    }

    [Fact]
    public void An_adaptive_loop_goes_busy_on_a_delivery_polls_on_the_short_interval_and_drops_hints()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        schedule.Hint(A);
        Succeeded(schedule, schedule.Next(ObservationWake.Signal), delivered: true);

        schedule.Busy.Should().BeTrue();
        schedule.Hint(B).Should().BeFalse("a busy loop reads everything on its interval anyway");
        _clock.Advance(Poll);
        var busy = schedule.Next(ObservationWake.Timer);
        busy.Should().Be(Full(ObservationReaderSchedule.BusyCause));
        Succeeded(schedule, busy);
        schedule.Sleep().Should().Be(Poll);
    }

    [Fact]
    public void A_loop_going_busy_after_its_short_interval_has_passed_sleeps_not_at_all()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        _clock.Advance(TimeSpan.FromSeconds(2));
        schedule.Hint(A);
        Succeeded(schedule, schedule.Next(ObservationWake.Signal), delivered: true);

        schedule.Sleep().Should().Be(TimeSpan.Zero, "the last full round is already older than the busy interval");
    }

    [Fact]
    public void An_adaptive_loop_goes_quiet_after_eight_empty_full_rounds_and_can_go_busy_again_every_time()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        for (var cycle = 0; cycle < 3; cycle++)
        {
            FullRound(schedule, delivered: true);
            for (var empty = 1; empty < ObservationReaderSchedule.EmptyRoundsBeforeIdle; empty++)
            {
                FullRound(schedule, delivered: false);
                schedule.Busy.Should().BeTrue("cycle {0}, empty round {1}", cycle, empty);
            }

            FullRound(schedule, delivered: false);
            schedule.Busy.Should().BeFalse("cycle {0} ended after its eighth empty round", cycle);
        }
    }

    [Fact]
    public void Only_full_rounds_count_towards_an_adaptive_loop_going_quiet()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        FullRound(schedule, delivered: true);
        for (var i = 0; i < ObservationReaderSchedule.EmptyRoundsBeforeIdle; i++)
            schedule.Completed(ObservationRoundKind.Dirty, succeeded: true, delivered: false, fullReply: false);

        schedule.Busy.Should().BeTrue("a dirty round reads only the hinted instances, so its silence says nothing of the rest");
    }

    [Fact]
    public void A_hint_heard_during_the_round_that_makes_the_loop_busy_runs_no_dirty_round_after_it()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        _clock.Advance(Idle);
        var plan = schedule.Next(ObservationWake.Timer);
        schedule.Hint(A).Should().BeTrue("the loop is not busy yet while this round runs");
        Succeeded(schedule, plan, delivered: true);

        schedule.Next(ObservationWake.Signal).Kind.Should().Be(ObservationRoundKind.None,
            "a busy loop reads the hinted instance with everything else on its interval");
    }

    [Fact]
    public void Failed_full_rounds_do_not_count_towards_an_adaptive_loop_going_quiet()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        FullRound(schedule, delivered: true);
        for (var i = 0; i < ObservationReaderSchedule.EmptyRoundsBeforeIdle; i++)
            schedule.Completed(ObservationRoundKind.Full, succeeded: false, delivered: false, fullReply: false);

        schedule.Busy.Should().BeTrue("a round Redis refused read nothing, so it says nothing about the traffic");
    }

    [Fact]
    public void A_delivery_among_the_empty_rounds_starts_the_count_again()
    {
        var schedule = Started(ObservationReaderMode.Adaptive);
        FullRound(schedule, delivered: true);
        for (var i = 1; i < ObservationReaderSchedule.EmptyRoundsBeforeIdle; i++)
            FullRound(schedule, delivered: false);
        FullRound(schedule, delivered: true);
        for (var i = 1; i < ObservationReaderSchedule.EmptyRoundsBeforeIdle; i++)
            FullRound(schedule, delivered: false);

        schedule.Busy.Should().BeTrue("the delivery reset the count, so only seven empty rounds followed it");
    }

    private ObservationReaderSchedule Schedule(ObservationReaderMode mode) => new(mode, Poll, Idle, _clock);

    private ObservationReaderSchedule Started(ObservationReaderMode mode)
    {
        var schedule = Schedule(mode);
        Succeeded(schedule, schedule.Next(ObservationWake.Timer));
        return schedule;
    }

    private ObservationRoundPlan RetryAfter(ObservationReaderSchedule schedule, TimeSpan backoff)
    {
        _clock.Advance(backoff);
        var plan = schedule.Next(ObservationWake.Timer);
        plan.Should().Be(Full(ObservationReaderSchedule.RetryCause));
        return plan;
    }

    private static void FullRound(ObservationReaderSchedule schedule, bool delivered) =>
        schedule.Completed(ObservationRoundKind.Full, succeeded: true, delivered, fullReply: false);

    private static void Succeeded(ObservationReaderSchedule schedule, ObservationRoundPlan plan, bool delivered = false) =>
        schedule.Completed(plan.Kind, succeeded: true, delivered, fullReply: false);

    private static void Failed(ObservationReaderSchedule schedule, ObservationRoundPlan plan) =>
        schedule.Completed(plan.Kind, succeeded: false, delivered: false, fullReply: false);

    private static ObservationRoundPlan Full(string cause) => new(ObservationRoundKind.Full, cause, []);

    private sealed class StepClock : TimeProvider
    {
        private long _now = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan by) => _now += by.Ticks;
    }
}
