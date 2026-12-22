using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorSessionMachineTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static List<RingStarted> Rings(IEnumerable<MonitorEffect> fx) => fx.OfType<RingStarted>().ToList();

    private static List<ShowNotice> Notices(IEnumerable<MonitorEffect> fx, NoticeKind? kind = null)
        => fx.OfType<ShowNotice>().Where(notice => kind is null || notice.Kind == kind).ToList();

    private static HeartbeatAnswered Answer(MachineDriver d, BabyMonitorStateResponse state)
        => new(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Ok(state));

    [Fact]
    public void Starting_from_off_issues_exactly_one_session_request_and_starting_again_does_nothing()
    {
        var d = new MachineDriver();

        var first = d.Start();
        d.S.Phase.Should().Be(MonitorPhase.Starting);
        first.OfType<PostSession>().Should().ContainSingle();

        d.Start().Should().BeEmpty("a second start while starting is ignored");
        d.StartOk();
        d.Start().Should().BeEmpty("and so is a start while running");
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Running);
    }

    [Fact]
    public void A_session_answer_runs_the_profile_and_the_next_heartbeat_is_due_one_interval_later_not_earlier()
    {
        var d = new MachineDriver();
        d.Start();
        d.Advance(2 * Second);

        var fx = d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(Guid.NewGuid()))));

        fx.OfType<ContactSucceeded>().Should().ContainSingle();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Running);
        var answeredAt = d.Now;
        d.At(answeredAt + d.S.Interval - Second).OfType<PutHeartbeat>().Should().BeEmpty();
        d.At(answeredAt + d.S.Interval).OfType<PutHeartbeat>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(ApiOutcomeKind.WriteRefused)]
    [InlineData(ApiOutcomeKind.WriteUnconfirmed)]
    public void A_start_write_outcome_leaves_the_monitor_off_and_does_not_repost(ApiOutcomeKind kind)
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(kind)));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        Notices(fx, NoticeKind.WriteOutcome).Should().ContainSingle();
        d.Advance(TimeSpan.FromMinutes(1)).OfType<PostSession>().Should().BeEmpty();
    }

    [Fact]
    public void An_unconfirmed_heartbeat_is_not_a_failure_and_keeps_the_cadence()
    {
        var d = new MachineDriver();
        d.Start();
        d.StartOk();

        var fx = d.BeatFail(ApiOutcomeKind.WriteUnconfirmed);

        d.S.Failures.Should().Be(0);
        fx.OfType<ContactSucceeded>().Should().ContainSingle();
        d.S.NextRequestAt.Should().Be(d.Now + d.S.Interval);
    }

    [Theory]
    [InlineData(30, 90)]
    [InlineData(30, 30)]
    [InlineData(3, 900)]
    public void The_interval_never_exceeds_a_third_of_the_session_lifetime_unless_the_floor_is_higher(int asked, int ttl)
    {
        var t = MonitorTimings.Default;

        var interval = t.IntervalFor(asked, ttl);

        interval.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(Math.Max(ttl / 3.0, t.MinInterval.TotalSeconds)));
        interval.Should().BeGreaterThanOrEqualTo(t.MinInterval);
    }

    [Fact]
    public void A_session_answer_with_a_stale_sequence_is_ended_at_once_and_changes_nothing()
    {
        var d = new MachineDriver();
        d.Start();
        var stray = Guid.NewGuid();

        var fx = d.Send(new StartAnswered(d.S.Seq + 5, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(stray))));

        fx.OfType<DeleteSession>().Should().ContainSingle().Which.SessionId.Should().Be(stray);
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Starting);
    }

    [Fact]
    public void A_session_answer_that_arrives_after_a_stop_is_ended_not_adopted()
    {
        var d = new MachineDriver();
        d.Start();
        var seq = d.S.Seq;
        d.Send(new StopRequested(StopReason.User));
        var late = Guid.NewGuid();

        var fx = d.Send(new StartAnswered(seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(late))));

        fx.OfType<DeleteSession>().Should().ContainSingle().Which.SessionId.Should().Be(late);
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
    }

    [Fact]
    public void A_late_session_answer_does_not_leak_into_a_restarted_run()
    {
        var d = new MachineDriver();
        d.Start();
        var firstSeq = d.S.Seq;
        d.Send(new StopRequested(StopReason.User));
        d.Start();
        var late = Guid.NewGuid();

        var fx = d.Send(new StartAnswered(firstSeq, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(late))));

        fx.OfType<DeleteSession>().Should().ContainSingle();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Starting);
        d.S.SessionId.Should().BeNull();
    }

    [Fact]
    public void A_failed_stray_session_answer_is_simply_dropped()
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.Send(new StartAnswered(d.S.Seq + 3, ApiOutcome<BabyMonitorSessionResponse>.Failed(ApiOutcomeKind.Unavailable)));

        fx.Should().BeEmpty();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Starting);
    }

    [Fact]
    public void Start_answered_disabled_stops_without_deleting_anything()
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(ApiOutcomeKind.Disabled)));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        d.S.LastStop.Should().Be(StopReason.Disabled);
        fx.OfType<SessionStopped>().Should().ContainSingle().Which.Reason.Should().Be(StopReason.Disabled);
        fx.OfType<DeleteSession>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ApiOutcomeKind.ProfileGone)]
    [InlineData(ApiOutcomeKind.AccessRevoked)]
    public void Start_answered_profile_gone_or_revoked_stops_with_one_notice_and_never_loops(ApiOutcomeKind kind)
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(kind)));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        d.S.LastStop.Should().Be(StopReason.Revoked);
        Notices(fx, NoticeKind.Revoked).Should().ContainSingle();
        for (var i = 0; i < 10; i++)
        {
            d.Advance(Second).Should().BeEmpty();
        }
    }

    [Fact]
    public void Start_answered_session_limit_stops_with_one_notice()
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(ApiOutcomeKind.SessionLimit)));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        Notices(fx, NoticeKind.SessionLimit).Should().ContainSingle();
    }

    [Fact]
    public void A_start_that_keeps_failing_retries_on_the_backoff_and_shows_the_loss_exactly_at_the_link_loss_bound()
    {
        var d = new MachineDriver();
        var startedAt = d.Now;
        var issuedAt = new List<TimeSpan>();
        var lossAt = new List<TimeSpan>();
        var all = new List<MonitorEffect>();
        var fail = MachineDriver.Failing(ApiOutcomeKind.Unavailable);

        void Observe(IEnumerable<MonitorEffect> fx)
        {
            foreach (var effect in fx.ToList())
            {
                all.Add(effect);
                if (effect is PostSession)
                {
                    issuedAt.Add(d.Now);
                    Observe(d.Send(fail(effect)!));
                }
            }

            if (d.S.Loss is not null && lossAt.Count == 0)
            {
                lossAt.Add(d.Now);
            }
        }

        Observe(d.Start());
        while (d.Now < startedAt + d.T.LinkLossAfter + 5 * Second)
        {
            Observe(d.Advance(Second));
        }

        var expected = new List<TimeSpan> { startedAt };
        for (var failures = 1; expected[^1] + d.T.BackoffAfter(failures) < startedAt + d.T.LinkLossAfter + 5 * Second; failures++)
        {
            expected.Add(expected[^1] + d.T.BackoffAfter(failures));
        }

        issuedAt.Should().Equal(expected);
        lossAt.Should().ContainSingle().Which.Should().Be(startedAt + d.T.LinkLossAfter, "measured from the start, not one second earlier or later");
        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);
        Rings(all).Should().BeEmpty("a lost server is a status, never a ring");
    }

    [Fact]
    public void An_unacknowledged_episode_rings_once_and_the_same_answer_again_rings_nothing()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();

        var first = d.Beat(d.State(d.Episode(episode)));
        var again = d.Beat(d.State(d.Episode(episode)));

        Rings(first).Should().ContainSingle().Which.Kind.Should().Be(RingKind.Episode);
        d.S.Phase.Should().Be(MonitorPhase.Alarming);
        Rings(again).Should().BeEmpty();
    }

    [Fact]
    public void A_higher_ring_count_for_an_episode_this_phone_has_heard_is_a_quiet_notice_never_a_ring()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode, 1)));
        d.Advance(d.T.RingCap);
        d.S.Ring.Should().BeNull("the first ring is capped");

        var alert = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 2));
        var sameCount = d.Beat(d.State(d.Episode(episode, 2)));
        var higher = d.Beat(d.State(d.Episode(episode, 3)));
        var lower = d.Beat(d.State(d.Episode(episode, 2)));

        Rings(alert).Concat(Rings(sameCount)).Concat(Rings(higher)).Concat(Rings(lower)).Should().BeEmpty();
        Notices(alert, NoticeKind.Unanswered).Should().ContainSingle();
        Notices(sameCount).Should().BeEmpty();
        Notices(higher, NoticeKind.Unanswered).Should().ContainSingle();
        Notices(lower).Should().BeEmpty();
    }

    [Fact]
    public void An_alert_message_and_the_same_state_ring_once_in_either_order()
    {
        foreach (var messageFirst in new[] { true, false })
        {
            var d = new MachineDriver();
            d.Run();
            var episode = Guid.NewGuid();
            var commit = d.ServerNow + 10 * Second;
            var alert = d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: commit);
            var state = d.State(d.Episode(episode), committed: commit);
            var all = new List<MonitorEffect>();

            if (messageFirst)
            {
                all.AddRange(d.Receive(alert));
                all.AddRange(d.Beat(state));
            }
            else
            {
                all.AddRange(d.Beat(state));
                all.AddRange(d.Receive(alert));
            }

            Rings(all).Should().ContainSingle($"messageFirst={messageFirst}");
        }
    }

    [Fact]
    public void A_new_episode_rings_after_the_old_one_was_acknowledged_here_and_forgets_the_old_one()
    {
        var d = new MachineDriver();
        d.Run();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        d.Beat(d.State(d.Episode(first)));
        d.Send(new AcknowledgeRequested(first));
        d.S.AckLocal.Should().Be(first);

        var fx = d.Beat(d.State(d.Episode(second)));

        Rings(fx).Should().ContainSingle().Which.EpisodeId.Should().Be(second);
        d.S.AckLocal.Should().BeNull();
        d.S.Heard!.EpisodeId.Should().Be(second);
        d.S.EndedEpisodeId.Should().Be(first);
    }

    [Fact]
    public void An_admitted_state_without_an_episode_ends_the_ring_clears_the_episode_and_tombstones_it()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));

        d.Beat(d.State());

        d.S.Ring.Should().BeNull();
        d.S.OpenEpisodeId.Should().BeNull();
        d.S.Heard.Should().BeNull();
        d.S.EndedEpisodeId.Should().Be(episode);
        Rings(d.Beat(d.State(d.Episode(episode, 2)))).Should().BeEmpty("an ended episode cannot reopen");
    }

    [Fact]
    public void An_answer_produced_before_an_ended_message_cannot_ring_the_finished_episode()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        var commit = d.ServerNow + 5 * Second;
        d.Receive(d.Message(BabyMonitorMessageKinds.Ended, episode, reason: BabyMonitorReasons.Quiet, sentAt: commit));

        var fx = d.Beat(d.State(d.Episode(episode), committed: commit - Second));

        Rings(fx).Should().BeEmpty();
        d.S.OpenEpisodeId.Should().BeNull();
    }

    [Fact]
    public void An_acknowledgement_from_another_person_neither_stops_the_ring_nor_posts_a_notice()
    {
        var other = new MachineDriver();
        other.Run();
        var episode = Guid.NewGuid();
        other.Beat(other.State(other.Episode(episode)));

        var fx = other.Receive(other.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie"));

        other.S.Ring.Should().NotBeNull("only this phone's OK or the cap ends its ring");
        Notices(fx).Should().BeEmpty("this phone does not announce who answered elsewhere");

        var mine = new MachineDriver();
        mine.Run();
        mine.Beat(mine.State(mine.Episode(episode)));
        mine.Send(new AcknowledgeRequested(episode));

        Notices(mine.Receive(mine.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Me"))).Should().BeEmpty();
    }

    [Fact]
    public void Ok_during_an_episode_ring_acknowledges_and_silences_and_a_lagging_state_does_not_ring_again()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));

        var fx = d.Send(new AcknowledgeRequested(episode));

        fx.OfType<PostAcknowledge>().Should().ContainSingle().Which.EpisodeId.Should().Be(episode);
        d.S.Ring.Should().BeNull();
        Rings(d.Beat(d.State(d.Episode(episode)))).Should().BeEmpty("our acknowledgement is in flight");
    }

    [Fact]
    public void A_failed_acknowledgement_is_sent_again_with_every_heartbeat_until_the_state_reports_it()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Send(new AcknowledgeRequested(episode));
        d.Send(new AcknowledgeAnswered(episode, ApiOutcomeKind.Unavailable));
        d.S.AckPending.Should().BeTrue();

        for (var iteration = 2; iteration <= 5; iteration++)
        {
            d.Beat(d.State(d.Episode(episode))).OfType<PostAcknowledge>().Should().ContainSingle($"iteration {iteration} sends it again");
            d.Send(new AcknowledgeAnswered(episode, ApiOutcomeKind.NetworkFailure));
        }

        d.Beat(d.State(d.Episode(episode, acknowledged: true))).OfType<PostAcknowledge>().Should().BeEmpty();
        d.S.AckPending.Should().BeFalse();
    }

    [Fact]
    public void An_acknowledgement_for_an_episode_that_is_no_longer_current_settles_without_stopping_the_session()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Send(new AcknowledgeRequested(episode));

        d.Send(new AcknowledgeAnswered(episode, ApiOutcomeKind.EpisodeNotCurrent));

        d.S.AckPending.Should().BeFalse();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Running);
    }

    [Theory]
    [InlineData(ApiOutcomeKind.Disabled, StopReason.Disabled)]
    [InlineData(ApiOutcomeKind.AccessRevoked, StopReason.Revoked)]
    [InlineData(ApiOutcomeKind.ProfileGone, StopReason.Revoked)]
    public void An_acknowledgement_answered_with_a_stop_ends_the_session(ApiOutcomeKind kind, StopReason reason)
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Send(new AcknowledgeRequested(episode));

        d.Send(new AcknowledgeAnswered(episode, kind));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        d.S.LastStop.Should().Be(reason);
    }

    [Fact]
    public void An_acknowledgement_answer_for_another_episode_is_ignored()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Send(new AcknowledgeRequested(episode));

        d.Send(new AcknowledgeAnswered(Guid.NewGuid(), ApiOutcomeKind.Disabled));

        d.S.Lifecycle.Should().Be(MonitorLifecycle.Running);
    }

    [Fact]
    public void I_am_going_for_a_stale_episode_changes_nothing()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        var before = d.S;

        var fx = d.Send(new AcknowledgeRequested(Guid.NewGuid()));

        fx.Should().BeEmpty();
        d.S.Should().Be(before);
    }

    [Fact]
    public void A_reminder_after_this_phones_own_acknowledgement_is_a_quiet_notice_deduped_by_ring_count_and_never_a_ring()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Send(new AcknowledgeRequested(episode));

        var first = d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 2));
        var again = d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 2));
        var next = d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 3));

        Notices(first, NoticeKind.Reminder).Should().ContainSingle();
        Notices(again).Should().BeEmpty();
        Notices(next, NoticeKind.Reminder).Should().ContainSingle();
        Rings(first).Concat(Rings(again)).Concat(Rings(next)).Should().BeEmpty();
    }

    [Fact]
    public void A_reminder_during_an_episode_ring_leaves_the_ring_and_a_reminder_alone_never_rings()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.S.Ring.Should().NotBeNull();

        d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 2));
        d.S.Ring.Should().NotBeNull("a reminder follows another phone's OK, which does not end this ring");

        var fresh = new MachineDriver();
        fresh.Run();
        Rings(fresh.Receive(fresh.Message(BabyMonitorMessageKinds.Reminder, Guid.NewGuid(), 4))).Should().BeEmpty();
    }

    [Fact]
    public void An_acknowledged_state_does_not_silence_an_episode_ring_that_has_started()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));

        d.Beat(d.State(d.Episode(episode, acknowledged: true)));

        d.S.Ring.Should().NotBeNull();
        d.S.OpenAcknowledged.Should().BeTrue();
        d.Advance(d.T.RingCap);
        d.S.Ring.Should().BeNull("the cap still ends it");
    }

    [Fact]
    public void A_phone_that_first_hears_of_an_episode_acknowledged_elsewhere_does_not_ring()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();

        var fx = d.Beat(d.State(d.Episode(episode, acknowledged: true)));

        Rings(fx).Should().BeEmpty();
        d.S.Ring.Should().BeNull();
        Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1))).Should().BeEmpty();
    }

    [Fact]
    public void Ok_after_another_phone_acknowledged_ends_the_ring_here_without_a_second_acknowledge()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.Receive(d.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie"));
        d.S.Ring.Should().NotBeNull();

        var fx = d.Send(new AcknowledgeRequested(episode));

        d.S.Ring.Should().BeNull();
        d.S.AckLocal.Should().Be(episode);
        fx.OfType<PostAcknowledge>().Should().BeEmpty();
        Rings(d.Beat(d.State(d.Episode(episode, acknowledged: true)))).Should().BeEmpty();
    }

    [Fact]
    public void Ok_on_an_episode_ring_ends_it_and_leaves_no_timer_that_later_posts_a_notice_or_rings()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        var okAt = d.Now;

        var fx = d.Send(new AcknowledgeRequested(episode));

        fx.OfType<PostAcknowledge>().Should().ContainSingle().Which.EpisodeId.Should().Be(episode);
        d.S.Ring.Should().BeNull();
        var later = d.RunUntil(okAt + TimeSpan.FromMinutes(20), d.OkBeats(() => d.State(d.Episode(episode))));
        Notices(later).Should().BeEmpty("the server still lags, but this phone has answered");
        Rings(later).Should().BeEmpty();
    }

    [Theory]
    [InlineData(RingKind.Episode)]
    [InlineData(RingKind.Test)]
    public void A_ring_ends_at_the_cap_and_not_one_tick_earlier(RingKind kind)
    {
        var d = new MachineDriver();
        var sessionId = d.Run();
        var episode = Guid.NewGuid();
        Func<BabyMonitorStateResponse> still = () => kind == RingKind.Test ? d.State() : d.State(d.Episode(episode));
        if (kind == RingKind.Test)
        {
            d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId));
        }
        else
        {
            d.Beat(d.State(d.Episode(episode)));
        }

        var rangAt = d.Now;
        d.S.Ring!.Kind.Should().Be(kind);

        d.RunUntil(rangAt + d.T.RingCap - Second, d.OkBeats(still));
        d.S.Ring.Should().NotBeNull("one tick before the cap");
        d.RunUntil(rangAt + d.T.RingCap, d.OkBeats(still));

        d.S.Ring.Should().BeNull();
    }

    [Theory]
    [InlineData(ApiOutcomeKind.Unavailable, LossKind.NoServer)]
    [InlineData(ApiOutcomeKind.NetworkFailure, LossKind.NoServer)]
    [InlineData(ApiOutcomeKind.OtherFailure, LossKind.NoServer)]
    [InlineData(ApiOutcomeKind.Unauthorized, LossKind.SignInRequired)]
    public void Every_kind_of_heartbeat_failure_counts_towards_link_loss_measured_from_the_last_contact(ApiOutcomeKind failure, LossKind expected)
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat();
        var contact = d.Now;
        var all = new List<MonitorEffect>();

        all.AddRange(d.RunUntil(contact + d.T.LinkLossAfter - Second, MachineDriver.Failing(failure)));
        d.S.Loss.Should().BeNull("not one second early, however long the failures have run");
        all.AddRange(d.RunUntil(contact + d.T.LinkLossAfter, MachineDriver.Failing(failure)));

        d.S.Loss!.Kind.Should().Be(expected);
        d.S.Loss.Since.Should().Be(contact + d.T.LinkLossAfter);
        d.S.Phase.Should().Be(MonitorPhase.ConnectionLost);
        Rings(all).Should().BeEmpty();
    }

    [Fact]
    public void A_run_of_unconfirmed_heartbeats_still_raises_the_link_loss_from_the_last_state_received()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat();
        var contact = d.Now;

        d.RunUntil(contact + d.T.LinkLossAfter - Second, MachineDriver.Failing(ApiOutcomeKind.WriteUnconfirmed));
        d.S.Loss.Should().BeNull();
        d.RunUntil(contact + d.T.LinkLossAfter, MachineDriver.Failing(ApiOutcomeKind.WriteUnconfirmed));

        d.S.Loss!.Kind.Should().Be(LossKind.NoServer, "the answers carried no state, so the phone is blind to alarms");
    }

    [Fact]
    public void A_later_failure_of_another_kind_changes_the_kind_of_the_loss_and_keeps_when_it_began()
    {
        var d = new MachineDriver();
        d.Run();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, MachineDriver.Failing(ApiOutcomeKind.Unauthorized));
        var since = d.S.Loss!.Since;
        d.S.Loss.Kind.Should().Be(LossKind.SignInRequired);

        d.BeatFail(ApiOutcomeKind.Unavailable);

        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);
        d.S.Loss.Since.Should().Be(since);
    }

    [Fact]
    public void A_session_unknown_answer_is_followed_at_once_by_a_new_session_and_counts_as_contact()
    {
        var d = new MachineDriver();
        d.Run();

        var fx = d.BeatFail(ApiOutcomeKind.SessionUnknown);

        fx.OfType<PostSession>().Should().ContainSingle();
        d.S.SessionId.Should().BeNull();
        d.S.LastContactAt.Should().Be(d.Now);
        d.StartOk();
        d.S.Loss.Should().BeNull();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Running);
    }

    [Fact]
    public void A_session_that_cannot_be_re_created_shows_the_loss_sixty_seconds_after_the_404_not_after_the_last_ok()
    {
        var d = new MachineDriver();
        d.Run();
        d.BeatFail(ApiOutcomeKind.SessionUnknown);
        var unknownAt = d.Now;
        var fail = MachineDriver.Failing(ApiOutcomeKind.NetworkFailure);

        d.RunUntil(unknownAt + d.T.LinkLossAfter - Second, fail);
        d.S.Loss.Should().BeNull();
        d.RunUntil(unknownAt + d.T.LinkLossAfter, fail);

        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);
    }

    [Fact]
    public void The_evaluator_baseline_is_the_latest_session_start_after_a_re_create()
    {
        var d = new MachineDriver();
        d.Run(d.State(noCommit: true));
        d.At(d.Now + 118 * Second);
        d.Send(new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.SessionUnknown)));
        d.Advance(2 * Second);
        d.StartOk(state: d.State(noCommit: true));

        d.Beat(d.State(noCommit: true));

        d.S.EvaluatorStale.Should().BeFalse("30 s after the second start, however long ago the first one was");
    }

    [Fact]
    public void A_stale_evaluator_is_a_loss_and_a_fresh_commit_clears_it()
    {
        var d = new MachineDriver();
        d.Run();
        var committed = d.ServerNow;
        var all = d.RunUntil(d.Now + 100 * Second, d.OkBeats(() => d.State(committed: committed)));

        d.S.Loss!.Kind.Should().Be(LossKind.EvaluatorStale);
        Rings(all).Should().BeEmpty();

        d.Beat(d.State());

        d.S.Loss.Should().BeNull();
    }

    [Fact]
    public void A_camera_fault_reason_is_a_loss_until_a_state_stops_listing_it_and_a_message_alone_changes_nothing()
    {
        var d = new MachineDriver();
        d.Run();

        d.Receive(d.Message(BabyMonitorMessageKinds.Health, reason: "camera-offline"));
        d.S.Loss.Should().BeNull("a health message is not the source of camera faults");

        var all = d.Beat(d.State(health: ["camera-offline"]));
        d.S.Loss!.Kind.Should().Be(LossKind.CameraOffline);
        Rings(all).Should().BeEmpty();
        d.Beat(d.State(health: ["camera-offline"]));
        d.S.Loss.Should().NotBeNull("the fault still holds");

        d.Beat(d.State());
        d.S.Loss.Should().BeNull();
    }

    [Fact]
    public void A_fault_reason_this_build_has_never_heard_of_is_a_fault_too()
    {
        var d = new MachineDriver();
        d.Run();

        d.Beat(d.State(health: ["something-from-slice-9"]));

        d.S.Loss!.Kind.Should().Be(LossKind.CameraHealth);
    }

    [Fact]
    public void An_episode_ring_and_a_loss_together_show_the_ring_and_keep_the_loss_for_the_status()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(health: ["camera-offline"], episode: d.Episode(Guid.NewGuid())));

        d.S.Phase.Should().Be(MonitorPhase.Alarming);
        d.S.Loss!.Kind.Should().Be(LossKind.CameraOffline);
    }

    [Fact]
    public void Motion_stuck_gives_one_notice_per_onset_and_never_a_fault_and_a_message_gives_nothing()
    {
        var d = new MachineDriver();
        d.Run();

        Notices(d.Receive(d.Message(BabyMonitorMessageKinds.Health, reason: BabyMonitorReasons.MotionStuck))).Should().BeEmpty();
        Notices(d.Beat(d.State(health: [BabyMonitorReasons.MotionStuck])), NoticeKind.MotionStuck).Should().ContainSingle();
        d.S.Loss.Should().BeNull("motion-stuck is a heads-up, not a camera fault");
        Notices(d.Beat(d.State(health: [BabyMonitorReasons.MotionStuck]))).Should().BeEmpty();
        d.Beat(d.State());
        Notices(d.Beat(d.State(health: [BabyMonitorReasons.MotionStuck])), NoticeKind.MotionStuck).Should().ContainSingle("a State without it re-arms the notice");
    }

    [Fact]
    public void A_revoked_message_ends_the_session_with_one_notice_and_later_messages_are_ignored()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();

        var fx = d.Receive(d.Message(BabyMonitorMessageKinds.Revoked));

        fx.OfType<DeleteSession>().Should().ContainSingle().Which.SessionId.Should().Be(sessionId);
        Notices(fx, NoticeKind.Revoked).Should().ContainSingle();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1)).Should().BeEmpty();
    }

    [Fact]
    public void A_heartbeat_answered_access_revoked_deletes_the_session_but_disabled_does_not()
    {
        var revoked = new MachineDriver();
        revoked.Run();
        var fx = revoked.BeatFail(ApiOutcomeKind.AccessRevoked);
        fx.OfType<DeleteSession>().Should().ContainSingle();
        revoked.S.LastStop.Should().Be(StopReason.Revoked);

        var disabled = new MachineDriver();
        disabled.Run();
        var off = disabled.BeatFail(ApiOutcomeKind.Disabled);
        off.OfType<DeleteSession>().Should().BeEmpty();
        disabled.S.LastStop.Should().Be(StopReason.Disabled);
    }

    [Fact]
    public void A_test_message_rings_only_for_this_phones_own_session_and_never_over_an_episode_ring()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();

        Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: Guid.NewGuid()))).Should().BeEmpty();
        var own = Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId)));
        own.Should().ContainSingle().Which.Kind.Should().Be(RingKind.Test);

        var episode = new MachineDriver();
        var episodeSession = episode.Run();
        episode.Beat(episode.State(episode.Episode(Guid.NewGuid())));
        Rings(episode.Receive(episode.Message(BabyMonitorMessageKinds.Test, sessionId: episodeSession))).Should().BeEmpty();
        episode.S.Ring!.Kind.Should().Be(RingKind.Episode);
        episode.Send(new AcknowledgeRequested(episode.S.OpenEpisodeId));
        Rings(episode.Receive(episode.Message(BabyMonitorMessageKinds.Test, sessionId: episodeSession))).Should().ContainSingle("once the episode ring is over, a test rings");

        var before = new MachineDriver();
        before.Start();
        Rings(before.Receive(before.Message(BabyMonitorMessageKinds.Test, sessionId: Guid.NewGuid()))).Should().BeEmpty("no session yet");
    }

    [Fact]
    public void A_profile_change_ends_the_episode_with_a_notice_and_a_refresh_even_when_a_state_ended_it_first_but_a_quiet_end_does_neither()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        var commit = d.ServerNow + 5 * Second;
        d.Beat(d.State(d.Episode(episode), committed: d.ServerNow));
        d.Beat(d.State(committed: commit));

        var fx = d.Receive(d.Message(BabyMonitorMessageKinds.Ended, episode, reason: BabyMonitorReasons.ProfileChanged, sentAt: commit));

        Notices(fx, NoticeKind.ProfileChanged).Should().ContainSingle();
        fx.OfType<RefreshProfiles>().Should().ContainSingle();

        var quiet = new MachineDriver();
        quiet.Run();
        var other = Guid.NewGuid();
        quiet.Beat(quiet.State(quiet.Episode(other)));
        var quietFx = quiet.Receive(quiet.Message(BabyMonitorMessageKinds.Ended, other, reason: BabyMonitorReasons.Quiet));
        quiet.S.Ring.Should().BeNull();
        quietFx.OfType<ShowNotice>().Should().BeEmpty();
        quietFx.OfType<RefreshProfiles>().Should().BeEmpty();
    }

    [Fact]
    public void An_ended_message_for_another_open_episode_is_ignored()
    {
        var d = new MachineDriver();
        d.Run();
        var open = Guid.NewGuid();
        d.Beat(d.State(d.Episode(open)));

        var fx = d.Receive(d.Message(BabyMonitorMessageKinds.Ended, Guid.NewGuid(), reason: BabyMonitorReasons.ProfileChanged));

        fx.Should().BeEmpty();
        d.S.OpenEpisodeId.Should().Be(open);
        d.S.Ring.Should().NotBeNull();
    }

    [Fact]
    public void An_unknown_kind_or_a_message_missing_a_required_field_is_ignored()
    {
        var d = new MachineDriver();
        d.Run();
        var before = d.S;

        d.Receive(d.Message("something-new")).Should().BeEmpty();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episodeId: null, ringCount: 1)).Should().BeEmpty();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, Guid.NewGuid(), ringCount: null)).Should().BeEmpty();
        d.Receive(d.Message(BabyMonitorMessageKinds.Ended, episodeId: null)).Should().BeEmpty();

        d.S.Should().Be(before);
    }

    [Fact]
    public void Stopping_deletes_the_session_except_when_the_owner_changed()
    {
        var user = new MachineDriver();
        var sessionId = user.Run();
        user.Send(new StopRequested(StopReason.User)).OfType<DeleteSession>().Should().ContainSingle().Which.SessionId.Should().Be(sessionId);

        var owner = new MachineDriver();
        owner.Run();
        owner.Send(new StopRequested(StopReason.OwnerChanged)).OfType<DeleteSession>().Should().BeEmpty();
    }

    [Fact]
    public void Stopping_a_ringing_profile_ends_its_ring_and_a_stop_while_off_does_nothing()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(d.Episode(Guid.NewGuid())));

        d.Send(new StopRequested(StopReason.User));

        d.S.Ring.Should().BeNull();
        d.S.Lifecycle.Should().Be(MonitorLifecycle.Off);
        d.Send(new StopRequested(StopReason.User)).Should().BeEmpty();
    }

    [Fact]
    public void A_test_alarm_is_requested_only_for_a_running_session()
    {
        var d = new MachineDriver();
        d.Start();
        d.Send(new TestRequested()).Should().BeEmpty("no session yet");
        var sessionId = d.StartOk();

        d.Send(new TestRequested()).OfType<PostTestAlert>().Should().ContainSingle().Which.SessionId.Should().Be(sessionId);
    }

    [Fact]
    public void A_rate_limited_test_says_so_and_an_unreachable_one_says_so_and_wakes_the_heartbeat()
    {
        var d = new MachineDriver();
        d.Run();

        Notices(d.Send(new TestAnswered(ApiOutcomeKind.RateLimited)), NoticeKind.TestRateLimited).Should().ContainSingle();
        var failed = d.Send(new TestAnswered(ApiOutcomeKind.NetworkFailure));

        Notices(failed, NoticeKind.TestFailed).Should().ContainSingle();
        failed.OfType<PutHeartbeat>().Should().ContainSingle("the heartbeat finds out what is wrong");
    }

    [Fact]
    public void A_test_answered_with_a_stop_ends_the_session()
    {
        var d = new MachineDriver();
        d.Run();
        d.Send(new TestAnswered(ApiOutcomeKind.Disabled));
        d.S.LastStop.Should().Be(StopReason.Disabled);

        var gone = new MachineDriver();
        gone.Run();
        gone.Send(new TestAnswered(ApiOutcomeKind.ProfileGone));
        gone.S.LastStop.Should().Be(StopReason.Revoked);
    }

    [Fact]
    public void An_ok_that_names_no_episode_leaves_an_episode_ring_that_replaced_the_test_ring_alone()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();
        d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId));
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        d.S.Ring!.Kind.Should().Be(RingKind.Episode);

        var fx = d.Send(new AcknowledgeRequested(null));

        d.S.Ring!.Kind.Should().Be(RingKind.Episode, "the OK came from the test alarm, not from this episode");
        fx.OfType<PostAcknowledge>().Should().BeEmpty();
        d.S.AckLocal.Should().BeNull();
    }

    [Fact]
    public void Ok_during_a_test_ring_just_silences_it()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();
        d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId));
        d.S.Ring.Should().NotBeNull();

        var fx = d.Send(new AcknowledgeRequested(null));

        d.S.Ring.Should().BeNull();
        fx.OfType<PostAcknowledge>().Should().BeEmpty();
    }

    [Fact]
    public void The_heartbeat_loop_holds_across_ten_iterations_including_a_failure_and_the_return_to_the_interval()
    {
        var d = new MachineDriver();
        d.Run();

        for (var iteration = 1; iteration <= 10; iteration++)
        {
            var due = d.S.NextRequestAt;
            d.At(due - Second).OfType<PutHeartbeat>().Should().BeEmpty($"iteration {iteration} is not due yet");
            d.At(due).OfType<PutHeartbeat>().Should().ContainSingle($"iteration {iteration} issues exactly one request");
            d.At(due).Should().BeEmpty("a tick while a request is in flight issues nothing");
            d.At(due + 5 * Second).Should().BeEmpty();

            if (iteration == 6)
            {
                d.Send(new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.Unavailable)));
                d.S.InFlight.Should().BeFalse();
                d.S.NextRequestAt.Should().Be(d.Now + d.T.BackoffAfter(1), "a failure retries on the backoff, not the interval");
            }
            else
            {
                d.Send(Answer(d, d.State()));
                d.S.NextRequestAt.Should().Be(d.Now + d.S.Interval, $"iteration {iteration} schedules the next one interval ahead");
            }
        }

        d.S.Loss.Should().BeNull("one lost beat shows nothing");
    }

    [Fact]
    public void A_restored_connection_issues_a_heartbeat_at_once_unless_one_is_already_in_flight()
    {
        var d = new MachineDriver();
        d.Run();
        d.S.InFlight.Should().BeFalse();

        d.Send(new ConnectionRestored()).OfType<PutHeartbeat>().Should().ContainSingle();
        d.Send(new ConnectionRestored()).Should().BeEmpty("the first one is still in flight");
    }

    [Fact]
    public void A_dead_man_firing_is_a_loss_and_never_a_ring_and_the_next_contact_clears_it()
    {
        var d = new MachineDriver();
        d.Run();

        var fx = d.Send(new DeadManFired());

        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);
        Rings(fx).Should().BeEmpty();
        d.Beat();
        d.S.Loss.Should().BeNull();
    }

    public enum Stage { Off, Starting, Running }

    private static MachineDriver InStage(Stage stage)
    {
        var d = new MachineDriver();
        switch (stage)
        {
            case Stage.Starting:
                d.Start();
                break;
            case Stage.Running:
                d.Run();
                break;
        }

        return d;
    }

    private static IEnumerable<MonitorInput> EveryInput(MachineDriver d)
    {
        var episode = Guid.NewGuid();
        yield return new StartRequested("Nursery");
        yield return new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(Guid.NewGuid())));
        yield return new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(ApiOutcomeKind.Unavailable));
        yield return new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Ok(d.State(d.Episode(episode))));
        yield return new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.SessionUnknown));
        foreach (var kind in new[]
        {
            BabyMonitorMessageKinds.Alert, BabyMonitorMessageKinds.Reminder, BabyMonitorMessageKinds.Acknowledged,
            BabyMonitorMessageKinds.Ended, BabyMonitorMessageKinds.Health, BabyMonitorMessageKinds.Revoked, BabyMonitorMessageKinds.Test,
        })
        {
            yield return new MessageArrived(d.Message(kind, episode, 1, BabyMonitorReasons.ProfileChanged, "Jamie", d.S.SessionId));
        }

        yield return new AcknowledgeRequested(episode);
        yield return new AcknowledgeRequested(null);
        yield return new AcknowledgeAnswered(episode, ApiOutcomeKind.Ok);
        yield return new TestRequested();
        yield return new TestAnswered(ApiOutcomeKind.Ok);
        yield return new StopRequested(StopReason.User);
        yield return new ConnectionRestored();
        yield return new DeadManFired();
        yield return new Tick();
    }

    [Theory]
    [InlineData(Stage.Off)]
    [InlineData(Stage.Starting)]
    [InlineData(Stage.Running)]
    public void Every_input_in_every_lifecycle_reduces_without_throwing_and_an_off_profile_only_starts_on_a_start_request(Stage stage)
    {
        foreach (var input in EveryInput(InStage(stage)))
        {
            var d = InStage(stage);
            var act = () => d.Send(input);

            act.Should().NotThrow($"{input.GetType().Name} in {stage}");
            if (stage == Stage.Off && input is not StartRequested)
            {
                d.S.Lifecycle.Should().Be(MonitorLifecycle.Off, $"{input.GetType().Name} must not wake an off profile");
            }
        }
    }

    [Fact]
    public void A_stale_calm_state_cannot_end_an_episode_the_phone_just_heard_about_and_a_later_state_is_applied_to_it()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow;
        var episode = Guid.NewGuid();
        d.At(d.S.NextRequestAt);
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: c + Second));
        d.S.Ring.Should().NotBeNull();

        d.Send(Answer(d, d.State(committed: c)));

        d.S.Ring.Should().NotBeNull("the calm State was committed before the alert");
        d.S.EndedEpisodeId.Should().BeNull();
        d.S.OpenEpisodeId.Should().Be(episode);
        var later = d.Beat(d.State(d.Episode(episode, 2), committed: c + 30 * Second));
        Notices(later, NoticeKind.Unanswered).Should().ContainSingle();
        Rings(later).Should().BeEmpty();
    }

    [Fact]
    public void A_calm_state_committed_after_the_alert_ends_the_episode_and_a_late_alert_for_it_is_dropped()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow;
        var episode = Guid.NewGuid();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: c + Second));

        d.Beat(d.State(committed: c + 2 * Second));

        d.S.Ring.Should().BeNull();
        d.S.EndedEpisodeId.Should().Be(episode);
        var late = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 2, sentAt: c + Second));
        late.Should().BeEmpty();
    }

    [Fact]
    public void A_stale_unacknowledged_state_cannot_ring_an_episode_another_parent_acknowledged()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow + 5 * Second;
        var episode = Guid.NewGuid();
        d.Receive(d.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie", sentAt: c));

        var fx = d.Beat(d.State(d.Episode(episode), committed: c - Second));

        Rings(fx).Should().BeEmpty();
        d.S.OpenAcknowledged.Should().BeTrue();
    }

    [Fact]
    public void Inputs_from_one_commit_are_both_applied_and_ring_once()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow + 10 * Second;
        var episode = Guid.NewGuid();

        var alert = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: c));
        var state = d.Beat(d.State(d.Episode(episode), committed: c));

        Rings(alert).Should().ContainSingle();
        Rings(state).Should().BeEmpty();
        d.S.EpisodeAsOf.Should().Be(c);
    }

    [Fact]
    public void A_state_without_a_commit_time_is_applied_only_while_nothing_has_been_applied()
    {
        var first = new MachineDriver();
        var episode = Guid.NewGuid();
        first.Run(first.State(first.Episode(episode), noCommit: true));
        first.S.Ring.Should().NotBeNull("nothing had been applied yet, so the uncommitted State counts");

        var d = new MachineDriver();
        d.Run();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: d.ServerNow + Second));

        d.Beat(d.State(noCommit: true));

        d.S.Ring.Should().NotBeNull("an uncommitted calm State orders nothing, so it cannot undo the alert");
        d.S.OpenEpisodeId.Should().Be(episode);
    }

    [Fact]
    public void A_server_state_that_went_back_in_time_is_applied_and_later_messages_follow_its_clock()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat();
        var back = d.ServerNow - TimeSpan.FromMinutes(10);
        var episode = Guid.NewGuid();

        var fx = d.Beat(d.State(d.Episode(episode), serverTime: back, committed: back));

        Rings(fx).Should().ContainSingle();
        d.S.EpisodeAsOf.Should().Be(back);
        var next = Guid.NewGuid();
        var alert = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, next, 1, sentAt: back + 5 * Second));
        Rings(alert).Should().ContainSingle().Which.EpisodeId.Should().Be(next);
    }

    [Fact]
    public void A_message_from_before_a_backward_step_is_dropped_and_the_evaluator_clock_follows_the_new_baseline()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat();
        var c = d.ServerNow;
        var back = c - TimeSpan.FromHours(1);
        var third = Guid.NewGuid();

        var stepped = d.Beat(d.State(d.Episode(third), serverTime: back, committed: back));
        Rings(stepped).Should().ContainSingle();
        var straggler = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1, sentAt: c - Second));
        Rings(straggler).Should().BeEmpty();
        d.S.OpenEpisodeId.Should().Be(third);

        var next = d.Beat(d.State(d.Episode(third, 2), serverTime: back + 30 * Second, committed: back + 30 * Second));
        Notices(next, NoticeKind.Unanswered).Should().ContainSingle("the next State is applied");

        d.S.StartServerTime.Should().Be(back);
        d.Beat(d.State(serverTime: back + 120 * Second, committed: back + 30 * Second));
        d.S.EvaluatorStale.Should().BeTrue("staleness is judged from the new clock");
    }

    [Fact]
    public void A_message_may_run_ahead_of_the_last_answer_by_the_window_and_by_the_time_since_it_returned()
    {
        var d = new MachineDriver();
        d.Run();
        d.At(d.S.NextRequestAt);
        var receivedAt = d.Now;
        var state = d.State();
        d.Send(new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Ok(state)) { ReceivedAt = receivedAt });
        d.Now = receivedAt + 25 * Second;

        var ahead = Guid.NewGuid();
        var applied = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, ahead, 1, sentAt: state.ServerTimeUtc + 35 * Second));
        d.Now = receivedAt + 26 * Second;
        var tooFar = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1, sentAt: state.ServerTimeUtc + 61 * Second));

        Rings(applied).Should().ContainSingle().Which.EpisodeId.Should().Be(ahead);
        Rings(tooFar).Should().BeEmpty();
    }

    [Fact]
    public void An_older_alert_cannot_ring_an_episode_a_newer_state_already_replaced()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow + 10 * Second;
        var newer = Guid.NewGuid();
        d.Beat(d.State(d.Episode(newer), committed: c));

        var fx = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1, sentAt: c - 5 * Second));

        Rings(fx).Should().BeEmpty();
        d.S.OpenEpisodeId.Should().Be(newer);
    }

    [Fact]
    public void A_message_for_an_ended_episode_that_is_not_older_than_its_end_still_cannot_bring_it_back()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow + 5 * Second;
        var episode = Guid.NewGuid();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: c));
        d.Receive(d.Message(BabyMonitorMessageKinds.Ended, episode, reason: BabyMonitorReasons.Quiet, sentAt: c + Second));
        d.S.OpenEpisodeId.Should().BeNull();

        var again = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 2, sentAt: c + Second));

        Rings(again).Should().BeEmpty();
        d.S.OpenEpisodeId.Should().BeNull("an ended episode stays ended whatever its late messages say");
        d.S.Ring.Should().BeNull();
    }

    [Fact]
    public void A_state_older_than_the_newest_one_read_is_a_backward_step_even_when_that_newest_one_was_not_applied()
    {
        var d = new MachineDriver();
        d.Run();
        var c = d.ServerNow;
        var episode = Guid.NewGuid();
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1, sentAt: c + 20 * Second));
        d.Beat(d.State(committed: c + 10 * Second));
        d.S.Ring.Should().NotBeNull("a calm State committed before the alert cannot end it");

        d.Beat(d.State(committed: c + 5 * Second));

        d.S.Ring.Should().BeNull("a State older than the one just read means the evaluator's clock moved back, so it is applied");
        d.S.EndedEpisodeId.Should().Be(episode);
    }

    [Fact]
    public void A_message_is_measured_against_the_moment_the_answer_came_back_not_the_moment_it_was_processed()
    {
        var d = new MachineDriver();
        d.Run();
        d.At(d.S.NextRequestAt);
        var state = d.State();
        d.Send(new HeartbeatAnswered(d.S.Seq, ApiOutcome<BabyMonitorStateResponse>.Ok(state)) { ReceivedAt = d.Now - 10 * Second });

        var ahead = Guid.NewGuid();
        var fx = d.Receive(d.Message(BabyMonitorMessageKinds.Alert, ahead, 1, sentAt: state.ServerTimeUtc + 35 * Second));

        Rings(fx).Should().ContainSingle().Which.EpisodeId.Should().Be(ahead, "the answer is ten seconds old, so the server clock has moved on by then");
    }

    [Fact]
    public void Over_a_night_of_failures_the_phone_rings_once_and_a_detection_still_rings()
    {
        var d = new MachineDriver();
        d.Run();
        var rings = new List<RingStarted>();
        var calm = d.OkBeats();
        var fail = MachineDriver.Failing(ApiOutcomeKind.Unavailable);
        var committed = d.ServerNow;

        rings.AddRange(Rings(d.RunUntil(d.Now + TimeSpan.FromMinutes(20), fail)));
        rings.AddRange(Rings(d.RunUntil(d.Now + TimeSpan.FromMinutes(20), d.OkBeats(() => d.State(committed: committed)))));
        rings.AddRange(Rings(d.RunUntil(d.Now + TimeSpan.FromMinutes(20), d.OkBeats(() => d.State(health: ["camera-offline"])))));
        rings.AddRange(Rings(d.Send(new DeadManFired())));
        rings.AddRange(Rings(d.RunUntil(d.Now + TimeSpan.FromMinutes(20), calm)));

        rings.Should().ContainSingle().Which.Kind.Should().Be(RingKind.Lost);
        var episode = Guid.NewGuid();
        Rings(d.Beat(d.State(d.Episode(episode)))).Should().ContainSingle().Which.Kind.Should().Be(RingKind.Episode);
    }

    [Fact]
    public void A_test_message_rings_again_after_the_episode_ring_that_blocked_it_has_ended()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();
        d.Beat(d.State(d.Episode(Guid.NewGuid())));
        Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId))).Should().BeEmpty();

        d.Advance(d.T.RingCap);

        Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId))).Should().ContainSingle();
    }

    [Fact]
    public void After_a_restart_the_heard_episode_does_not_ring_again_but_keeps_its_notification_a_new_one_rings_and_an_ended_one_is_forgotten()
    {
        var episode = Guid.NewGuid();
        var d = new MachineDriver();
        d.Run(d.State(d.Episode(episode, 2)), heard: new BabyMonitorHeardEntry(d.ProfileId, episode, 2));
        d.S.Ring.Should().BeNull("the start answer shows the heard episode without ringing it");

        var same = d.Beat(d.State(d.Episode(episode, 2)));
        Rings(same).Should().BeEmpty();
        d.S.Heard!.EpisodeId.Should().Be(episode);
        BabyMonitorPresentation.HasAlarm(d.S).Should().BeTrue();

        Notices(d.Beat(d.State(d.Episode(episode, 3))), NoticeKind.Unanswered).Should().ContainSingle();
        Rings(d.Beat(d.State(d.Episode(Guid.NewGuid())))).Should().ContainSingle();

        var ended = new MachineDriver();
        ended.Run(heard: new BabyMonitorHeardEntry(ended.ProfileId, episode, 2));
        ended.S.Heard.Should().BeNull("a calm admitted State ends the episode, so the seed is cleared");
        Rings(ended.Beat(ended.State())).Should().BeEmpty();
    }

    [Fact]
    public void Joining_mid_episode_rings_once_whatever_the_ring_count_and_a_seed_for_an_older_episode_does_not_prevent_it()
    {
        var episode = Guid.NewGuid();
        var none = new MachineDriver();
        none.Run();
        Rings(none.Beat(none.State(none.Episode(episode, 4)))).Should().ContainSingle();
        Notices(none.Receive(none.Message(BabyMonitorMessageKinds.Alert, episode, 5)), NoticeKind.Unanswered).Should().ContainSingle();

        var older = new MachineDriver();
        older.Run(heard: new BabyMonitorHeardEntry(older.ProfileId, Guid.NewGuid(), 9));
        Rings(older.Beat(older.State(older.Episode(episode, 4)))).Should().ContainSingle();

        var message = new MachineDriver();
        message.Run();
        Rings(message.Receive(message.Message(BabyMonitorMessageKinds.Alert, episode, 3))).Should().ContainSingle();
    }

    [Fact]
    public void A_reconnect_keeps_what_the_phone_heard_across_a_re_created_session()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        var all = new List<MonitorEffect>();
        all.AddRange(d.Beat(d.State(d.Episode(episode, 1))));
        all.AddRange(d.BeatFail(ApiOutcomeKind.SessionUnknown));
        all.AddRange(d.Send(new StartAnswered(d.S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(d.SessionOk(Guid.NewGuid(), d.State(d.Episode(episode, 1)))))));
        all.AddRange(d.Beat(d.State(d.Episode(episode, 2))));
        all.AddRange(d.Send(new ConnectionRestored()));

        Rings(all).Should().ContainSingle("only the first ring of the episode");
    }

    [Fact]
    public void A_problem_chimes_only_the_first_time_in_a_problem_episode_and_the_latch_clears_after_a_quiet_spell_or_a_new_start()
    {
        var d = new MachineDriver();
        d.Run();
        var noServer = MachineDriver.Failing(ApiOutcomeKind.Unavailable);

        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, noServer);
        d.S.Loss!.Alerts.Should().BeTrue("the first appearance");
        d.Beat();
        d.S.Loss.Should().BeNull();
        var clearedAt = d.Now;

        d.RunUntil(clearedAt + 3 * TimeSpan.FromMinutes(1), d.OkBeats());
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, noServer);
        d.S.Loss!.Alerts.Should().BeFalse("a reappearance within the problem episode is silent");

        d.Beat();
        var quietSince = d.Now;
        d.RunUntil(quietSince + d.T.ProblemLatchClearAfter - Second, d.OkBeats());
        d.S.LossLatch.Should().NotBeEmpty("one tick short of the quiet spell");
        d.RunUntil(quietSince + d.T.ProblemLatchClearAfter, d.OkBeats());
        d.S.LossLatch.Should().BeEmpty();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, noServer);
        d.S.Loss!.Alerts.Should().BeTrue("after the quiet spell it is a new problem episode");
    }

    [Fact]
    public void The_latch_clears_in_the_very_pass_a_loss_reappears_after_the_quiet_spell()
    {
        var d = new MachineDriver();
        d.Run();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, MachineDriver.Failing(ApiOutcomeKind.Unavailable));
        d.Beat();
        var quietSince = d.Now;
        d.Advance(Second);
        d.S.LossLatch.Should().NotBeEmpty();

        d.Now = quietSince + 1 * Second + d.T.ProblemLatchClearAfter - 1 * Second;
        d.Send(new DeadManFired());

        d.S.Loss!.Alerts.Should().BeTrue();
    }

    [Fact]
    public void A_different_kind_appearing_while_another_is_latched_alerts_and_a_start_empties_the_latch()
    {
        var d = new MachineDriver();
        d.Run();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, MachineDriver.Failing(ApiOutcomeKind.Unavailable));
        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);

        d.Beat(d.State(health: ["camera-offline"]));
        d.S.Loss!.Kind.Should().Be(LossKind.CameraOffline);
        d.S.Loss.Alerts.Should().BeTrue("camera health was not latched");

        d.Send(new StopRequested(StopReason.User));
        d.Start();
        d.S.LossLatch.Should().BeEmpty();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Second, MachineDriver.Failing(ApiOutcomeKind.Unavailable));
        d.S.Loss!.Alerts.Should().BeTrue("a new run is a new problem episode");
    }

    [Fact]
    public void A_heartbeat_answer_for_an_older_request_changes_nothing()
    {
        var d = new MachineDriver();
        d.Run();
        d.At(d.S.NextRequestAt);
        d.S.InFlight.Should().BeTrue();
        var stale = new HeartbeatAnswered(d.S.Seq - 1, ApiOutcome<BabyMonitorStateResponse>.Ok(d.State(d.Episode(Guid.NewGuid()))));

        var fx = d.Send(stale);

        Rings(fx).Should().BeEmpty();
        d.S.InFlight.Should().BeTrue("the request the phone is waiting for has not answered");
        d.S.OpenEpisodeId.Should().BeNull();
    }

    [Fact]
    public void A_good_heartbeat_after_failures_still_reports_the_contact()
    {
        var d = new MachineDriver();
        d.Run();
        d.RunUntil(d.Now + 40 * Second, MachineDriver.Failing(ApiOutcomeKind.NetworkFailure));
        d.S.Failures.Should().BePositive();

        var fx = d.Beat();

        fx.OfType<ContactSucceeded>().Should().ContainSingle("the dead man re-arms on every contact, including the first one after a failure");
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static Func<MonitorEffect, MonitorInput?> Faulty(MachineDriver d, params string[] health) => d.OkBeats(() => d.State(health: health));

    private static MachineDriver InALossRing()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(health: [BabyMonitorReasons.NotListening]));
        d.RunUntil(d.S.Loss!.Since + 5 * Minute, Faulty(d, BabyMonitorReasons.NotListening));
        d.S.Ring!.Kind.Should().Be(RingKind.Lost);
        return d;
    }

    [Fact]
    public void Monitoring_broken_for_five_minutes_rings_once_and_not_a_second_earlier()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(health: [BabyMonitorReasons.NotListening]));
        var since = d.S.Loss!.Since;

        Rings(d.RunUntil(since + 5 * Minute - Second, Faulty(d, BabyMonitorReasons.NotListening))).Should().BeEmpty();
        var ring = Rings(d.RunUntil(since + 5 * Minute, Faulty(d, BabyMonitorReasons.NotListening))).Should().ContainSingle().Subject;

        ring.Kind.Should().Be(RingKind.Lost);
        ring.EpisodeId.Should().BeNull();
        d.S.Phase.Should().Be(MonitorPhase.ConnectionLost, "the room is not watched while the phone says so aloud");
        Rings(d.RunUntil(since + 60 * Minute, Faulty(d, BabyMonitorReasons.NotListening))).Should().BeEmpty("one loss gives one ring");
    }

    [Theory]
    [InlineData(ApiOutcomeKind.Unavailable)]
    [InlineData(ApiOutcomeKind.Unauthorized)]
    public void A_server_that_never_answers_the_start_rings_too(ApiOutcomeKind failure)
    {
        var d = new MachineDriver();
        d.Start();

        var fx = d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * Minute, MachineDriver.Failing(failure));

        Rings(fx).Should().ContainSingle().Which.Kind.Should().Be(RingKind.Lost);
    }

    [Fact]
    public void A_loss_whose_cause_changes_on_the_way_still_rings_five_minutes_after_it_began()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(health: [BabyMonitorReasons.NotListening]));
        var since = d.S.Loss!.Since;

        var fx = d.RunUntil(since + 2 * Minute, Faulty(d, BabyMonitorReasons.NoPicture));
        d.S.Loss!.Kind.Should().Be(LossKind.NoPicture);
        fx.AddRange(d.RunUntil(since + 4 * Minute, MachineDriver.Failing(ApiOutcomeKind.Unavailable)));
        d.S.Loss!.Kind.Should().Be(LossKind.NoServer);
        Rings(fx).Should().BeEmpty();

        Rings(d.RunUntil(since + 5 * Minute, MachineDriver.Failing(ApiOutcomeKind.Unavailable))).Should().ContainSingle();
    }

    [Fact]
    public void Four_minutes_of_broken_monitoring_do_not_ring()
    {
        var d = new MachineDriver();
        d.Run();
        var fx = d.RunUntil(d.Now + 4 * Minute, Faulty(d, BabyMonitorReasons.CameraOffline));

        fx.AddRange(d.RunUntil(d.Now + 10 * Minute, d.OkBeats()));

        Rings(fx).Should().BeEmpty();
    }

    [Fact]
    public void A_phone_set_to_never_ring_for_broken_monitoring_does_not()
    {
        var d = new MachineDriver { T = MonitorTimings.Default with { LossRingAfter = null } };
        d.Run();

        Rings(d.RunUntil(d.Now + 60 * Minute, MachineDriver.Failing(ApiOutcomeKind.Unavailable))).Should().BeEmpty();

        d.S.Loss.Should().NotBeNull();
    }

    [Fact]
    public void A_loss_ring_ends_after_twenty_seconds_or_as_soon_as_monitoring_is_back()
    {
        var capped = InALossRing();
        var startedAt = capped.Now;
        capped.RunUntil(startedAt + 19 * Second, Faulty(capped, BabyMonitorReasons.NotListening));
        capped.S.Ring.Should().NotBeNull();
        capped.RunUntil(startedAt + 20 * Second, Faulty(capped, BabyMonitorReasons.NotListening));
        capped.S.Ring.Should().BeNull();

        var recovered = InALossRing();
        recovered.Beat(recovered.State());
        recovered.S.Ring.Should().BeNull();
    }

    [Fact]
    public void A_detection_during_a_loss_ring_replaces_it_and_the_loss_does_not_ring_again()
    {
        var d = InALossRing();
        var episode = Guid.NewGuid();

        Rings(d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1))).Should().ContainSingle().Which.Kind.Should().Be(RingKind.Episode);

        d.S.Ring!.Kind.Should().Be(RingKind.Episode);
        d.S.Phase.Should().Be(MonitorPhase.Alarming);
        var later = d.RunUntil(d.Now + 5 * Minute, d.OkBeats(() => d.State(d.Episode(episode), health: [BabyMonitorReasons.NotListening])));
        Rings(later).Should().BeEmpty();
    }

    [Fact]
    public void A_loss_that_becomes_due_while_an_alarm_rings_waits_until_the_alarm_is_over()
    {
        var d = new MachineDriver();
        d.Run();
        d.Beat(d.State(health: [BabyMonitorReasons.NoPicture]));
        var since = d.S.Loss!.Since;
        var episode = Guid.NewGuid();
        d.RunUntil(since + 5 * Minute - 10 * Second, Faulty(d, BabyMonitorReasons.NoPicture));
        d.Receive(d.Message(BabyMonitorMessageKinds.Alert, episode, 1));
        Func<BabyMonitorStateResponse> crying = () => d.State(d.Episode(episode), health: [BabyMonitorReasons.NoPicture]);

        Rings(d.RunUntil(since + 5 * Minute + 10 * Second, d.OkBeats(crying))).Should().BeEmpty();
        d.S.Ring!.Kind.Should().Be(RingKind.Episode);

        Rings(d.Send(new AcknowledgeRequested(episode))).Should().ContainSingle().Which.Kind.Should().Be(RingKind.Lost);
    }

    [Fact]
    public void Ok_during_a_loss_ring_silences_it_and_answers_no_episode()
    {
        var d = InALossRing();
        d.Send(new AcknowledgeRequested(null)).OfType<PostAcknowledge>().Should().BeEmpty();
        d.S.Ring.Should().BeNull();

        var open = InALossRing();
        var episode = Guid.NewGuid();
        open.Receive(open.Message(BabyMonitorMessageKinds.Acknowledged, episode));
        open.S.Ring!.Kind.Should().Be(RingKind.Lost);
        open.Send(new AcknowledgeRequested(episode)).OfType<PostAcknowledge>().Should().BeEmpty();
        open.S.Ring.Should().BeNull();
        open.S.AckLocal.Should().BeNull();
    }

    [Fact]
    public void A_new_loss_rings_again_only_after_ten_minutes_without_a_loss()
    {
        var d = InALossRing();
        d.RunUntil(d.Now + Minute, Faulty(d, BabyMonitorReasons.NotListening));
        d.Beat(d.State());
        d.RunUntil(d.Now + 3 * Minute, d.OkBeats());

        Rings(d.RunUntil(d.Now + 8 * Minute, Faulty(d, BabyMonitorReasons.CameraOffline))).Should().BeEmpty("the ring of ten minutes ago still stands for it");

        d.Beat(d.State());
        d.RunUntil(d.Now + d.T.ProblemLatchClearAfter, d.OkBeats());
        Rings(d.RunUntil(d.Now + 8 * Minute, Faulty(d, BabyMonitorReasons.CameraOffline))).Should().ContainSingle();
    }
}
