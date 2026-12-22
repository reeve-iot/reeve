using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorPresentationTests
{
    private static readonly DateTimeOffset LocalOrigin = new(2026, 10, 8, 2, 0, 0, TimeSpan.Zero);

    private static BabyMonitorAlarmContent? Alarm(MachineDriver d) => BabyMonitorPresentation.Alarm(d.S, 2, LocalOrigin, [d.S]);

    private static (MachineDriver Driver, Guid Episode) Ringing()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Beat(d.State(d.Episode(episode)));
        return (d, episode);
    }

    [Fact]
    public void The_alarm_notification_exists_after_the_ring_is_capped()
    {
        var (d, episode) = Ringing();
        Alarm(d).Should().NotBeNull();

        d.Advance(d.T.RingCap);
        d.S.Ring.Should().BeNull();
        var capped = Alarm(d);
        capped.Should().NotBeNull("an unanswered episode stays on screen after its ring ended");
        capped!.EpisodeId.Should().Be(episode);
        capped.Slot.Should().Be(2);
    }

    [Fact]
    public void The_alarm_notification_is_gone_when_the_episode_is_acknowledged_here_or_ends_or_the_session_stops()
    {
        var here = Ringing();
        here.Driver.Send(new AcknowledgeRequested(here.Episode));
        Alarm(here.Driver).Should().BeNull("our own acknowledgement answers it");

        var ended = Ringing();
        ended.Driver.Receive(ended.Driver.Message(BabyMonitorMessageKinds.Ended, ended.Episode, reason: BabyMonitorReasons.Quiet));
        Alarm(ended.Driver).Should().BeNull();

        var calm = Ringing();
        calm.Driver.Beat(calm.Driver.State());
        Alarm(calm.Driver).Should().BeNull();

        var stopped = Ringing();
        stopped.Driver.Send(new StopRequested(StopReason.User));
        Alarm(stopped.Driver).Should().BeNull();
    }

    [Fact]
    public void Another_phones_acknowledgement_leaves_a_rung_episodes_notification_standing_until_this_phone_answers()
    {
        var (d, episode) = Ringing();
        d.Receive(d.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie"));
        d.Advance(d.T.RingCap);
        Alarm(d)!.EpisodeId.Should().Be(episode);

        d.Beat(d.State(d.Episode(episode, acknowledged: true)));
        Alarm(d).Should().NotBeNull("a state showing the acknowledgement changes nothing here either");

        d.Send(new AcknowledgeRequested(episode));
        Alarm(d).Should().BeNull();
    }

    [Fact]
    public void A_restarted_phone_that_rang_before_keeps_the_episodes_notification_when_another_phone_acknowledges()
    {
        var d = new MachineDriver();
        var episode = Guid.NewGuid();
        d.Run(d.State(d.Episode(episode, 1)), heard: new BabyMonitorHeardEntry(d.ProfileId, episode, 1));
        d.S.Ring.Should().BeNull("this phone already rang for the episode before the restart");
        Alarm(d)!.EpisodeId.Should().Be(episode);

        d.Receive(d.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie"));

        Alarm(d)!.EpisodeId.Should().Be(episode);
        d.Send(new AcknowledgeRequested(episode));
        Alarm(d).Should().BeNull();
    }

    [Fact]
    public void A_phone_that_first_hears_of_an_episode_through_a_reminder_has_no_alarm_notification()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();

        d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 4));

        Alarm(d).Should().BeNull("a reminder follows another phone's OK; this phone never rang");
        d.S.OpenAcknowledged.Should().BeTrue();
    }

    [Fact]
    public void A_new_episode_replaces_the_alarm_notification_of_the_old_one()
    {
        var (d, first) = Ringing();
        var second = Guid.NewGuid();

        d.Beat(d.State(d.Episode(second)));

        Alarm(d)!.EpisodeId.Should().Be(second);
        Alarm(d)!.EpisodeId.Should().NotBe(first);
    }

    [Fact]
    public void A_test_ring_has_a_notification_that_is_gone_after_the_cap()
    {
        var d = new MachineDriver();
        var sessionId = d.Run();
        d.Receive(d.Message(BabyMonitorMessageKinds.Test, sessionId: sessionId));
        var test = Alarm(d);
        test.Should().NotBeNull();
        test!.Kind.Should().Be(RingKind.Test);

        d.Advance(d.T.RingCap);

        Alarm(d).Should().BeNull();
    }

    [Fact]
    public void An_episode_the_phone_has_not_rung_has_no_alarm_notification()
    {
        var d = new MachineDriver();
        d.Run();
        var episode = Guid.NewGuid();
        d.Receive(d.Message(BabyMonitorMessageKinds.Acknowledged, episode, subject: "Jamie"));
        Alarm(d).Should().BeNull();

        d.Receive(d.Message(BabyMonitorMessageKinds.Reminder, episode, 2));
        Alarm(d).Should().BeNull("a reminder is a quiet notice and rings nothing");

        var unheard = d.S with { OpenEpisodeId = episode, OpenAcknowledged = false, Heard = null };
        BabyMonitorPresentation.Alarm(unheard, 1, LocalOrigin, [unheard]).Should().BeNull();
    }

    [Fact]
    public void A_heard_ring_of_another_episode_gives_no_notification_for_the_open_one()
    {
        var (d, _) = Ringing();
        var other = d.S with { Heard = new HeardRing(Guid.NewGuid(), 1, TimeSpan.Zero) };

        BabyMonitorPresentation.Alarm(other, 1, LocalOrigin, [other]).Should().BeNull("the phone has not rung the open episode");
    }

    [Fact]
    public void The_alarm_content_does_not_change_as_time_passes()
    {
        var (d, _) = Ringing();
        var before = Alarm(d);

        d.Advance(30 * TimeSpan.FromSeconds(1));
        d.Advance(30 * TimeSpan.FromSeconds(1));

        Alarm(d).Should().Be(before, "the runtime re-posts only on a change, and a minute passing is not one");
    }

    [Fact]
    public void The_problem_content_lists_each_live_profile_with_a_loss_with_its_alert_flag_and_is_null_when_none_has_one()
    {
        var calm = new MachineDriver("Nursery");
        calm.Run();
        var lost = new MachineDriver("Den");
        lost.Run();
        lost.RunUntil(lost.Now + lost.T.LinkLossAfter + MonitorTimings.Default.MinInterval, MachineDriver.Failing(ApiOutcomeKind.Unavailable));
        var off = new MachineDriver("Attic");

        BabyMonitorPresentation.Problem([calm.S, off.S]).Should().BeNull();
        var content = BabyMonitorPresentation.Problem([calm.S, lost.S, off.S])!;

        var item = content.Items.Should().ContainSingle().Subject;
        item.ProfileName.Should().Be("Den");
        item.Kind.Should().Be(LossKind.NoServer);
        item.Alerts.Should().BeTrue();
        content.Title.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void A_loss_ring_says_the_monitor_is_not_working_and_names_the_cause_of_every_room_once()
    {
        var nursery = new MachineDriver("Nursery");
        nursery.Run();
        nursery.RunUntil(nursery.Now + 6 * TimeSpan.FromMinutes(1), nursery.OkBeats(() => nursery.State(health: [BabyMonitorReasons.NotListening])));
        var ringing = nursery.S with { Ring = new MonitorRing(RingKind.Lost, nursery.Now, null) };
        MonitorSession Offline(string name) => MonitorSession.Off(Guid.NewGuid(), name) with
        {
            Lifecycle = MonitorLifecycle.Running, Loss = new MonitorLoss(LossKind.NoServer, nursery.Now, true),
        };

        var content = BabyMonitorPresentation.Alarm(ringing, 2, LocalOrigin, [ringing, Offline("Den"), Offline("Attic")])!;

        content.Kind.Should().Be(RingKind.Lost);
        content.EpisodeId.Should().BeNull();
        content.Title.Should().Be("The baby monitor is not working");
        content.Body.Split('\n').Should().HaveCount(2, "two rooms that lost the same server say so once")
            .And.Contain(line => line.Contains("Nobody hears Nursery"));
        BabyMonitorPresentation.HasAlarm(ringing).Should().BeFalse("a loss ring is not an alarm that waits for an answer");
    }

    [Fact]
    public void Problem_content_compares_by_value()
    {
        var d = new MachineDriver();
        d.Run();
        d.RunUntil(d.Now + d.T.LinkLossAfter + 5 * TimeSpan.FromSeconds(1), MachineDriver.Failing(ApiOutcomeKind.Unavailable));

        var a = BabyMonitorPresentation.Problem([d.S]);
        var b = BabyMonitorPresentation.Problem([d.S]);

        BabyMonitorPresentation.Same(a, b).Should().BeTrue();
        BabyMonitorPresentation.Same(a, null).Should().BeFalse();
        BabyMonitorPresentation.Same(null, null).Should().BeTrue();
    }
}
