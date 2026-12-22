using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorRuntimeTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Start_takes_the_wake_lock_and_arms_the_dead_man_before_the_first_request_has_answered()
    {
        using var rig = new RuntimeRig();
        var gate = Gate();
        rig.Api.StartGate = gate.Task;
        var seenWhenChanged = new List<(int WakeLocks, int Armed)>();
        rig.Activity.LiveChanged += () => seenWhenChanged.Add((rig.Wake.Acquires, rig.DeadMan.Armed.Count));
        var profile = RuntimeRig.Profile();

        await rig.Runtime.StartAsync([profile], CancellationToken.None);

        rig.Wake.Acquires.Should().Be(1);
        rig.DeadMan.Armed.Should().Equal(rig.Clock.GetUtcNow() + BabyMonitorRuntime.DeadManLead);
        seenWhenChanged.Should().Equal([(1, 1)], "the foreground service starts from this event, so the guards come first");
        rig.Runtime.HasLiveSessions.Should().BeTrue();
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Starting);

        gate.SetResult();
        await rig.Runtime.WhenIdleAsync();
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task Start_asks_the_server_with_the_installation_id()
    {
        using var rig = new RuntimeRig(installationId: "phone-42");
        var profile = RuntimeRig.Profile();

        await rig.StartAsync(profile);

        rig.Api.Starts.Should().Equal([(profile.Id, "phone-42")]);
    }

    [Fact]
    public async Task Start_without_a_stored_installation_id_invents_one_and_keeps_it()
    {
        using var rig = new RuntimeRig(installationId: null);
        var first = RuntimeRig.Profile("First");
        var second = RuntimeRig.Profile("Second");

        await rig.StartAsync(first);
        await rig.StartAsync(second);

        var ids = rig.Api.Starts.Select(start => start.InstallationId).ToList();
        ids.Should().HaveCount(2).And.OnlyContain(id => id.Length > 0);
        ids.Distinct().Should().ContainSingle("one phone is one installation");
    }

    [Fact]
    public async Task Start_beyond_the_cap_refuses_the_extra_profile_and_only_that_one()
    {
        using var rig = new RuntimeRig();
        var profiles = Enumerable.Range(1, BabyMonitorRuntime.MaxRunning + 1).Select(n => RuntimeRig.Profile($"Room {n}")).ToArray();

        var refused = await rig.StartAsync(profiles);

        refused.Should().Equal(profiles[^1].Id);
        rig.Runtime.Snapshot.Where(view => view.Phase != MonitorPhase.Off).Should().HaveCount(BabyMonitorRuntime.MaxRunning);
        rig.Api.Starts.Should().HaveCount(BabyMonitorRuntime.MaxRunning);
        rig.Wake.Acquires.Should().Be(1, "one run, one wake lock");
    }

    [Fact]
    public async Task Start_of_a_profile_that_is_already_running_does_nothing()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        var refused = await rig.StartAsync(profile);

        refused.Should().BeEmpty();
        rig.Api.Starts.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_second_profile_started_while_running_joins_the_run_without_a_second_wake_lock()
    {
        using var rig = new RuntimeRig();
        var activityRaised = 0;
        rig.Activity.LiveChanged += () => activityRaised++;
        await rig.StartAsync(RuntimeRig.Profile("One"));

        await rig.StartAsync(RuntimeRig.Profile("Two"));

        rig.Wake.Acquires.Should().Be(1);
        activityRaised.Should().Be(1, "the activity flips once, when the first session goes live");
    }

    [Fact]
    public async Task The_slot_of_a_stopped_profile_is_handed_to_the_next_one_started()
    {
        using var rig = new RuntimeRig();
        var profiles = Enumerable.Range(1, BabyMonitorRuntime.MaxRunning).Select(n => RuntimeRig.Profile($"Room {n}")).ToArray();
        await rig.StartAsync(profiles);
        await rig.HubAsync(rig.Message(profiles[1].Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        var slotOfSecond = rig.Notifier.Alarms.Single().Slot;
        await rig.Runtime.StopAsync(profiles[1].Id);
        var newcomer = RuntimeRig.Profile("Newcomer");

        await rig.StartAsync(newcomer);
        await rig.HubAsync(rig.Message(newcomer.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.Notifier.Alarms.Last().ProfileId.Should().Be(newcomer.Id);
        rig.Notifier.Alarms.Last().Slot.Should().Be(slotOfSecond, "slots are the notification ids; a free one is reused");
    }

    [Fact]
    public async Task Concurrent_profiles_hold_distinct_slots()
    {
        using var rig = new RuntimeRig();
        var profiles = Enumerable.Range(1, BabyMonitorRuntime.MaxRunning).Select(n => RuntimeRig.Profile($"Room {n}")).ToArray();
        await rig.StartAsync(profiles);

        foreach (var profile in profiles)
        {
            await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        }

        rig.Notifier.Alarms.Select(alarm => alarm.Slot).Should().OnlyHaveUniqueItems().And.HaveCount(BabyMonitorRuntime.MaxRunning);
    }

    [Fact]
    public async Task Start_remembers_what_runs_and_what_ran()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");

        await rig.StartAsync(one, two);

        rig.Store.Running.Select(entry => entry.ProfileId).Should().BeEquivalentTo([one.Id, two.Id]);
        rig.Store.Running.Should().NotBeEmpty().And.OnlyContain(entry => entry.SessionId != null, "the answered session ids are persisted for a fresh process");
        rig.Store.Running.Single(entry => entry.ProfileId == one.Id).SessionId.Should().Be(rig.Api.SessionOf(one.Id));
        rig.Store.LastRun.Should().BeEquivalentTo([one.Id, two.Id]);
    }

    [Fact]
    public async Task Stopping_one_profile_keeps_the_other_and_updates_what_ran()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);

        await rig.Runtime.StopAsync(one.Id);
        await rig.Runtime.WhenIdleAsync();

        rig.View(one.Id).Phase.Should().Be(MonitorPhase.Off);
        rig.View(one.Id).LastStop.Should().Be(StopReason.User);
        rig.View(two.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Api.Ends.Should().Equal([(one.Id, rig.Api.SessionOf(one.Id))]);
        rig.Store.Running.Select(entry => entry.ProfileId).Should().Equal(two.Id);
        rig.Store.LastRun.Should().Equal(two.Id);
        rig.Wake.IsHeld.Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_the_last_profile_releases_the_wake_lock_once_and_stops_the_clock()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Runtime.StopAsync(profile.Id);
        await rig.Runtime.WhenIdleAsync();
        var heartbeats = rig.Api.HeartbeatCount;
        await rig.PassAsync(5 * Minute);

        rig.Wake.Releases.Should().Be(1);
        rig.DeadMan.Disarms.Should().BeGreaterThan(0);
        rig.DeadMan.Current.Should().BeNull();
        rig.Api.HeartbeatCount.Should().Be(heartbeats, "an idle runtime does not poll");
        rig.Runtime.HasLiveSessions.Should().BeFalse();
    }

    [Fact]
    public async Task A_new_run_after_a_finished_one_takes_the_wake_lock_again()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.Runtime.StopAsync(profile.Id);
        await rig.Runtime.WhenIdleAsync();

        await rig.StartAsync(profile);

        rig.Wake.Acquires.Should().Be(2);
        rig.Wake.IsHeld.Should().BeTrue();
        await rig.PassAsync(Minute);
        rig.Api.HeartbeatCount.Should().BeGreaterThan(0, "the clock was recreated for the new run");
    }

    [Fact]
    public async Task The_activity_event_fires_when_the_first_session_goes_live_and_when_the_last_one_ends()
    {
        using var rig = new RuntimeRig();
        var flips = new List<bool>();
        rig.Activity.LiveChanged += () => flips.Add(rig.Activity.HasLiveSessions);
        var profile = RuntimeRig.Profile();

        await rig.StartAsync(profile);
        await rig.Runtime.StopAsync(profile.Id);
        await rig.Runtime.WhenIdleAsync();

        flips.Should().Equal(true, false);
    }

    [Fact]
    public async Task A_calm_run_beats_every_interval_and_the_dead_man_stays_ahead_of_the_clock()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        for (var i = 0; i < 10; i++)
        {
            await rig.PassAsync(TimeSpan.FromSeconds(30));
            rig.DeadMan.Current.Should().BeAfter(
                rig.Clock.GetUtcNow() + MonitorTimings.Default.LinkLossAfter,
                "a live runtime re-arms on every contact, so the alarm only fires if the process died");
        }

        rig.Api.HeartbeatCount.Should().BeInRange(9, 12);
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Notifier.Alarms.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_contact_rearms_the_dead_man_a_full_lead_ahead()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());

        await rig.PassAsync(TimeSpan.FromSeconds(30));

        rig.DeadMan.Current.Should().Be(rig.Clock.GetUtcNow() + BabyMonitorRuntime.DeadManLead);
    }

    [Fact]
    public async Task The_dead_man_is_rearmed_by_every_successful_heartbeat_and_each_time_later()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());

        for (var i = 1; i <= 10; i++)
        {
            var before = rig.DeadMan.Current;
            await rig.PassAsync(MonitorTimings.Default.MaxInterval);
            rig.DeadMan.Current.Should().BeAfter(before!.Value, $"iteration {i} must re-arm");
        }
    }

    [Fact]
    public async Task A_failed_heartbeat_does_not_push_the_dead_man_forward()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        var armed = rig.DeadMan.Armed.Count;
        var current = rig.DeadMan.Current;
        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(
            ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure));

        await rig.PassAsync(TimeSpan.FromSeconds(40));

        rig.Api.HeartbeatCount.Should().BeGreaterThan(2);
        rig.DeadMan.Armed.Count.Should().Be(armed, "only a contact that reached the server re-arms the switch");
        rig.DeadMan.Current.Should().Be(current);
    }

    [Fact]
    public async Task A_heartbeat_that_throws_is_a_failed_contact_and_the_loop_carries_on()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var failing = true;
        rig.Api.HeartbeatOverride = (_, _) => failing
            ? throw new InvalidOperationException("transport blew up")
            : Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Ok(rig.Api.StateFor(profile.Id)));

        await rig.PassAsync(MonitorTimings.Default.LinkLossAfter + TimeSpan.FromSeconds(20));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.ConnectionLost);
        rig.View(profile.Id).Loss.Should().Be(LossKind.NoServer);
        rig.Player.Plays.Should().BeEmpty("a failure never rings");
        rig.Notifier.ProblemPosts.Should().ContainSingle();

        failing = false;
        await rig.PassAsync(TimeSpan.FromSeconds(40));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Notifier.ProblemCancels.Should().Be(1, "the connection came back, so the problem notification goes");
    }

    [Fact]
    public async Task A_start_that_throws_is_retried_and_the_session_comes_up_later()
    {
        using var rig = new RuntimeRig();
        var attempts = 0;
        rig.Api.StartOverride = _ =>
        {
            attempts++;
            return attempts < 3
                ? throw new HttpRequestException("no route")
                : Task.FromResult(ApiOutcome<BabyMonitorSessionResponse>.Ok(
                    new BabyMonitorSessionResponse(Guid.NewGuid(), 30, 90, rig.Api.StateFor(Guid.Empty))));
        };
        var profile = RuntimeRig.Profile();

        await rig.StartAsync(profile);
        await rig.PassAsync(TimeSpan.FromSeconds(30));

        attempts.Should().BeGreaterThanOrEqualTo(3);
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task A_session_the_server_forgot_is_started_again_with_the_same_installation_id()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.SessionUnknown));
        await rig.StartAsync(profile);

        await rig.PassAsync(TimeSpan.FromSeconds(30));

        rig.Api.Starts.Count.Should().BeGreaterThan(1, "an unknown session is re-created");
        rig.Api.Starts.Select(start => start.InstallationId).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task The_stored_run_follows_the_session_id_when_the_server_forgets_the_session()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var first = rig.Api.SessionOf(profile.Id);
        var forgot = true;
        rig.Api.HeartbeatOverride = (id, _) => forgot
            ? Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.SessionUnknown))
            : Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Ok(rig.Api.StateFor(id)));

        await rig.PassAsync(TimeSpan.FromSeconds(35));
        forgot = false;
        await rig.PassAsync(TimeSpan.FromSeconds(5));

        var current = rig.Api.SessionOf(profile.Id);
        current.Should().NotBe(first);
        rig.Store.Running.Should().ContainSingle().Which.SessionId.Should().Be(current, "an orphan reconcile ends the session the entry names");
    }

    [Fact]
    public async Task Stopping_everything_also_clears_stored_entries_nothing_in_this_process_owns()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());
        rig.Store.Running = [.. rig.Store.Running, new BabyMonitorRunningEntry(Guid.NewGuid(), "Left behind", null, 4)];

        await rig.Runtime.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3));

        rig.Store.Running.Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_everything_with_nothing_running_still_clears_the_stored_run()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "Left behind", Guid.NewGuid(), 2)];

        await rig.Runtime.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3));

        rig.Store.Running.Should().BeEmpty("a sign-out leaves nothing of the previous run to reconcile");
    }

    [Fact]
    public async Task An_alert_rings_the_player_and_posts_the_alarm_notification_alerting()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile("Nursery");
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));

        rig.Player.Plays.Should().ContainSingle();
        rig.Player.Plays[0].MaxDuration.Should().Be(MonitorTimings.Default.RingCap);
        var post = rig.Notifier.AlarmPosts.Should().ContainSingle().Subject;
        post.Alert.Should().BeTrue("a ring that started posts its notification with the heads-up and the full-screen intent");
        post.Content.ProfileId.Should().Be(profile.Id);
        post.Content.EpisodeId.Should().Be(episode);
        post.Content.Title.Should().Contain("Nursery");
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Alarming);
    }

    [Fact]
    public async Task The_same_ring_heard_twice_rings_once_and_a_higher_ring_count_is_only_a_quiet_notice()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        rig.Notifier.Alarms.Should().HaveCount(1);
        rig.Player.Plays.Should().HaveCount(1);

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 2));

        rig.Player.Plays.Should().HaveCount(1, "a re-ring of a heard episode never sounds");
        rig.Notifier.AlarmPosts.Should().ContainSingle().Which.Alert.Should().BeTrue("only the first ring alerts and a quiet notice does not re-post the same content");
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(NoticeKind.Unanswered, profile.Name, null).Title);
    }

    [Fact]
    public async Task The_heard_set_is_written_when_it_changes_and_not_again_by_every_heartbeat_that_repeats_it()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(episode);
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        var written = rig.Store.HeardWrites;
        written.Should().BePositive();

        await rig.PassAsync(TimeSpan.FromSeconds(95));

        rig.Store.HeardWrites.Should().Be(written, "the same ring heard again changes nothing worth a write");
    }

    [Fact]
    public async Task Two_profiles_ringing_share_one_player_that_plays_for_each_new_ring_and_stops_only_when_nothing_rings()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.StartAsync(one, two);
        await rig.HubAsync(rig.Message(one.Id, BabyMonitorMessageKinds.Alert, first, 1));
        await rig.HubAsync(rig.Message(two.Id, BabyMonitorMessageKinds.Alert, second, 1));
        rig.Player.Plays.Should().HaveCount(2, "the second ring restarts the cap");

        await rig.Runtime.AcknowledgeAsync(one.Id, first);
        rig.Player.IsPlaying.Should().BeTrue("the other profile is still ringing");
        rig.Player.StopCalls.Should().Be(0);

        await rig.Runtime.AcknowledgeAsync(two.Id, second);

        rig.Player.IsPlaying.Should().BeFalse();
        rig.Player.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_heartbeat_answer_while_a_ring_is_on_does_not_restart_a_player_that_stopped_itself()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(episode);
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        rig.Player.Plays.Should().ContainSingle();
        rig.Player.SelfStop();

        await rig.PassAsync(TimeSpan.FromSeconds(35));

        rig.View(profile.Id).Ring.Should().NotBeNull("the machine's ring is still on at 35 s");
        rig.Player.Plays.Should().ContainSingle("only a ring that starts calls Play, never an idle player");
    }

    [Fact]
    public async Task A_message_is_routed_to_its_own_profile_only()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);

        await rig.HubAsync(rig.Message(two.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.View(two.Id).Phase.Should().Be(MonitorPhase.Alarming);
        rig.View(one.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task A_message_for_a_profile_this_phone_is_not_running_is_ignored()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());

        await rig.HubAsync(rig.Message(Guid.NewGuid(), BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.Player.Plays.Should().BeEmpty();
        rig.Notifier.Alarms.Should().BeEmpty();
    }

    [Fact]
    public async Task Ok_acknowledges_the_open_episode_on_the_server_and_stops_the_alarm()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));

        await rig.Runtime.AcknowledgeAsync(profile.Id, episode);
        await rig.Runtime.WhenIdleAsync();

        rig.Api.Acknowledges.Should().Equal([(profile.Id, episode)]);
        rig.Player.IsPlaying.Should().BeFalse();
        rig.Notifier.Cancelled.Should().Contain((profile.Id, rig.Notifier.Alarms[0].Slot));
    }

    [Fact]
    public async Task An_acknowledge_that_fails_is_sent_again_on_the_next_heartbeat_until_it_lands()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        var episode = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(episode);
        await rig.StartAsync(profile);
        var attempts = 0;
        rig.Api.AcknowledgeOverride = (_, _) => ++attempts == 1
            ? throw new HttpRequestException("offline")
            : Task.FromResult(ApiOutcomeKind.Ok);

        await rig.Runtime.AcknowledgeAsync(profile.Id, episode);
        await rig.Runtime.WhenIdleAsync();
        rig.Api.Acknowledges.Should().HaveCount(1);

        await rig.PassAsync(TimeSpan.FromSeconds(30));
        rig.Api.Acknowledges.Should().HaveCount(2, "the first send never arrived");

        await rig.PassAsync(TimeSpan.FromSeconds(60));
        rig.Api.Acknowledges.Should().HaveCount(2, "once it lands the heartbeat stops repeating it");
    }

    [Fact]
    public async Task A_ring_is_handed_the_stored_level()
    {
        using var rig = new RuntimeRig();
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 40 };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.Player.Plays[0].Settings.VolumePercent.Should().Be(40);
    }

    [Fact]
    public async Task A_change_made_after_start_applies_to_the_next_ring_for_every_per_ring_setting()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        rig.Player.Plays[^1].Settings.VolumePercent.Should().Be(AlarmVolume.DefaultPercent);

        rig.Store.Settings = rig.Store.Settings with { VolumePercent = 100, Style = AlarmStyle.VibrationOnly, Sound = AlarmSound.Pulse };
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.Player.Plays[^1].Settings.Should().Match<BabyMonitorPhoneSettings>(s =>
            s.VolumePercent == 100 && s.Style == AlarmStyle.VibrationOnly && s.Sound == AlarmSound.Pulse);
    }

    [Fact]
    public async Task A_test_alarm_after_a_change_made_during_the_run_plays_at_the_new_level()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Store.Settings = rig.Store.Settings with { VolumePercent = 15 };
        var test = rig.Message(profile.Id, BabyMonitorMessageKinds.Test) with { SessionId = rig.Api.SessionOf(profile.Id) };

        await rig.HubAsync(test);

        rig.Player.Plays[^1].Settings.VolumePercent.Should().Be(15);
    }

    [Fact]
    public async Task A_settings_read_that_fails_at_ring_time_still_rings_with_the_default_level()
    {
        using var rig = new RuntimeRig();
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 70, Sound = AlarmSound.Pulse };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Store.SettingsReadThrows = new InvalidOperationException("prefs unreadable");

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.Player.Plays.Should().ContainSingle().Which.Settings.Should().Be(BabyMonitorPhoneSettings.Default);
    }

    [Fact]
    public async Task A_test_alarm_is_handed_the_stored_level()
    {
        using var rig = new RuntimeRig();
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 40 };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        var test = rig.Message(profile.Id, BabyMonitorMessageKinds.Test) with { SessionId = rig.Api.SessionOf(profile.Id) };

        await rig.HubAsync(test);

        rig.Player.Plays.Should().NotBeEmpty();
        rig.Player.Plays[0].Settings.VolumePercent.Should().Be(40);
    }

    [Fact]
    public async Task A_test_alert_is_requested_for_the_running_session()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Runtime.SendTestAsync(profile.Id);
        await rig.Runtime.WhenIdleAsync();

        rig.Api.Tests.Should().Equal([(profile.Id, rig.Api.SessionOf(profile.Id))]);
    }

    [Fact]
    public async Task One_profile_answered_as_disabled_stops_all_of_them_with_a_single_notice()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        var three = RuntimeRig.Profile("Three");
        await rig.StartAsync(one, two, three);
        rig.Api.HeartbeatOverride = (profileId, _) => Task.FromResult(profileId == one.Id
            ? ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.Disabled)
            : ApiOutcome<BabyMonitorStateResponse>.Ok(rig.Api.StateFor(profileId)));

        await rig.PassAsync(TimeSpan.FromSeconds(30));
        await rig.Runtime.WhenIdleAsync();

        rig.Runtime.Snapshot.Should().NotBeEmpty().And.OnlyContain(view => view.Phase == MonitorPhase.Off && view.LastStop == StopReason.Disabled);
        var notice = BabyMonitorCopy.Notice(RuntimeNotice.Disabled);
        rig.Notifier.Infos.Count(info => info.Title == notice.Title).Should().Be(1);
        rig.Wake.Releases.Should().Be(1);
        rig.Api.Ends.Should().BeEmpty("the server already ended them");
    }

    [Fact]
    public async Task Stop_all_ends_every_session_on_the_server_and_clears_the_phone()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);
        await rig.HubAsync(rig.Message(one.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        await rig.Runtime.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3));

        rig.Runtime.Snapshot.Should().NotBeEmpty().And.OnlyContain(view => view.Phase == MonitorPhase.Off && view.LastStop == StopReason.SignOut);
        rig.Api.Ends.Select(end => end.ProfileId).Should().BeEquivalentTo([one.Id, two.Id]);
        rig.Store.Running.Should().BeEmpty();
        rig.Notifier.CancelAllCalls.Should().BeGreaterThan(0);
        rig.Player.IsPlaying.Should().BeFalse();
        rig.Wake.IsHeld.Should().BeFalse();
    }

    [Fact]
    public async Task Stop_all_waits_for_the_deletes_but_gives_up_after_its_budget_on_the_fake_clock()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);
        var held = Gate();
        rig.Api.EndGate = held.Task;
        var budget = TimeSpan.FromSeconds(3);
        var begun = rig.Clock.GetUtcNow();

        var stopping = rig.Runtime.StopAllAsync(StopReason.SignOut, budget);
        await rig.UntilAsync(() => rig.Api.Ends.Count == 2, "both deletes began");
        await rig.WhenTimerAsync(budget);

        rig.Clock.Advance(budget - TimeSpan.FromSeconds(1));
        stopping.IsCompleted.Should().BeFalse("it waits out the budget for the deletes first");
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));

        stopping.IsCompleted.Should().BeTrue("a hung delete must not hold sign-out hostage");
        (rig.Clock.GetUtcNow() - begun).Should().BeGreaterThanOrEqualTo(budget, "it waited for the deletes first");
        rig.Api.Ends.Should().HaveCount(2);
        rig.Store.Running.Should().BeEmpty();

        held.SetResult();
        await rig.Runtime.WhenIdleAsync();
    }

    [Fact]
    public async Task Stop_all_with_quick_deletes_returns_without_the_clock_moving()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());
        var begun = rig.Clock.GetUtcNow();

        await rig.Runtime.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30));

        rig.Clock.GetUtcNow().Should().Be(begun);
    }

    [Fact]
    public async Task A_different_signed_in_user_ends_the_previous_owners_sessions_and_wipes_their_local_state()
    {
        using var rig = new RuntimeRig();
        var previous = Guid.NewGuid();
        var next = Guid.NewGuid();
        rig.OwnedBy(previous);
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Runtime.EnsureOwnerAsync(next);

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Off);
        rig.View(profile.Id).LastStop.Should().Be(StopReason.OwnerChanged);
        rig.Store.ClearCalls.Should().Be(1);
        rig.Store.Owner.Should().Be(next);
        rig.Notifier.CancelAllCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_start_by_a_newly_signed_in_user_settles_the_owner_first_so_the_late_sign_in_check_keeps_the_session()
    {
        using var rig = new RuntimeRig();
        var next = Guid.NewGuid();
        rig.Store.Owner = Guid.NewGuid();
        rig.Session.CurrentUser = TestData.DefaultUser with { Id = next };
        var profile = RuntimeRig.Profile();

        await rig.StartAsync(profile);
        await rig.Runtime.EnsureOwnerAsync(next);

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Store.Owner.Should().Be(next);
        rig.Store.ClearCalls.Should().Be(1, "the previous owner's state is wiped once, before the start");
    }

    [Fact]
    public async Task A_start_while_the_sign_in_owner_check_is_still_running_is_not_stopped_by_it()
    {
        using var rig = new RuntimeRig();
        var next = Guid.NewGuid();
        rig.Store.Owner = Guid.NewGuid();
        rig.Session.CurrentUser = TestData.DefaultUser with { Id = next };
        var hold = Gate();
        rig.Store.NextOwnerReadHold = hold.Task;
        var profile = RuntimeRig.Profile();

        var signInCheck = rig.Runtime.EnsureOwnerAsync(next);
        var start = rig.Runtime.StartAsync([profile], CancellationToken.None);
        hold.SetResult();
        await Task.WhenAll(signInCheck, start);
        await rig.Runtime.WhenIdleAsync();

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Store.ClearCalls.Should().Be(1);
    }

    [Fact]
    public async Task The_same_user_signing_in_again_changes_nothing()
    {
        using var rig = new RuntimeRig();
        var user = Guid.NewGuid();
        rig.OwnedBy(user);
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Runtime.EnsureOwnerAsync(user);

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Store.ClearCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_first_user_to_sign_in_becomes_the_owner_without_wiping_anything()
    {
        using var rig = new RuntimeRig();
        var user = Guid.NewGuid();

        await rig.Runtime.EnsureOwnerAsync(user);

        rig.Store.Owner.Should().Be(user);
        rig.Store.ClearCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_session_without_a_known_user_is_not_an_owner_change()
    {
        using var rig = new RuntimeRig();
        rig.OwnedBy(Guid.NewGuid());
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Runtime.EnsureOwnerAsync(null);

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Store.ClearCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_session_teardown_leaves_the_monitor_running_and_does_not_end_anything()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.Session.LogoutAsync();
        await rig.Runtime.WhenIdleAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(30));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Api.Ends.Should().BeEmpty();
        rig.Wake.Releases.Should().Be(0);
    }

    [Fact]
    public async Task Unauthorized_heartbeats_first_give_a_quiet_sign_in_notification_and_never_a_silent_stop()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.Unauthorized));
        await rig.Session.LogoutAsync();

        await rig.PassAsync(TimeSpan.FromSeconds(90));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.ConnectionLost);
        rig.View(profile.Id).Loss.Should().Be(LossKind.SignInRequired);
        var post = rig.Notifier.ProblemPosts.Should().ContainSingle().Subject;
        post.Alert.Should().BeTrue("the first appearance of a problem chimes once");
        post.Content.Items.Single().Kind.Should().Be(LossKind.SignInRequired);
        rig.Player.Plays.Should().BeEmpty();
        rig.Api.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_in_event_makes_every_session_poll_at_once()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);
        var before = rig.Api.HeartbeatCount;

        rig.Session.RaiseSessionChanged();
        await rig.Runtime.WhenIdleAsync();

        rig.Api.HeartbeatCount.Should().Be(before + 2, "no waiting for the next interval");
    }

    [Fact]
    public async Task A_session_change_while_signed_out_does_not_poll()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());
        var before = rig.Api.HeartbeatCount;
        rig.Session.IsAuthenticated = false;

        rig.Session.RaiseSessionChanged();
        await rig.Runtime.WhenIdleAsync();

        rig.Api.HeartbeatCount.Should().Be(before);
    }

    [Fact]
    public async Task A_hub_resync_makes_every_session_poll_at_once()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile("One"), RuntimeRig.Profile("Two"));
        var before = rig.Api.HeartbeatCount;

        rig.Updates.RaiseResynchronised();
        await rig.Runtime.WhenIdleAsync();

        rig.Api.HeartbeatCount.Should().Be(before + 2);
    }

    [Fact]
    public async Task While_the_hub_is_down_a_contact_nudges_it_but_at_most_once_in_thirty_seconds()
    {
        using var rig = new RuntimeRig();
        rig.Updates.ConnectsOnStart = false;
        await rig.StartAsync(RuntimeRig.Profile());
        rig.Updates.StartCalls.Should().Be(1, "the first contact nudges");

        rig.Session.RaiseSessionChanged();
        await rig.Runtime.WhenIdleAsync();
        rig.Updates.StartCalls.Should().Be(1, "a second contact inside the window does not");

        await rig.PassAsync(TimeSpan.FromSeconds(40));
        rig.Updates.StartCalls.Should().Be(2, "after the window a contact nudges again");
    }

    [Fact]
    public async Task A_connected_hub_is_not_nudged()
    {
        using var rig = new RuntimeRig();
        await rig.Updates.StartAsync();
        var startsBefore = rig.Updates.StartCalls;

        await rig.StartAsync(RuntimeRig.Profile());
        await rig.PassAsync(TimeSpan.FromSeconds(60));

        rig.Updates.StartCalls.Should().Be(startsBefore);
    }

    [Fact]
    public async Task A_signed_out_phone_does_not_nudge_the_hub()
    {
        using var rig = new RuntimeRig();
        rig.Updates.ConnectsOnStart = false;
        rig.Session.IsAuthenticated = false;

        await rig.StartAsync(RuntimeRig.Profile());
        await rig.PassAsync(TimeSpan.FromSeconds(60));

        rig.Updates.StartCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_nudge_that_brings_the_hub_up_makes_every_session_poll_at_once()
    {
        using var rig = new RuntimeRig();

        await rig.StartAsync(RuntimeRig.Profile());

        rig.Updates.StartCalls.Should().Be(1);
        rig.Api.HeartbeatCount.Should().BeGreaterThan(0, "messages missed while the hub was down are caught up by a poll");
    }

    [Fact]
    public async Task The_auto_stop_time_ends_every_session_at_that_minute_and_says_so()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { AutoStopAt = new TimeOnly(7, 30) };
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);

        await rig.PassAsync(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        rig.Runtime.Snapshot.Should().NotBeEmpty().And.OnlyContain(view => view.Phase == MonitorPhase.Active, "one second early");

        await rig.PassAsync(TimeSpan.FromSeconds(1));

        rig.Runtime.Snapshot.Should().NotBeEmpty().And.OnlyContain(view => view.Phase == MonitorPhase.Off && view.LastStop == StopReason.AutoStop);
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.AutoStop, "07:30").Title);
        rig.Wake.Releases.Should().Be(1);
    }

    private static async Task<BabyMonitorSettingsViewModel> OpenSettingsAsync(RuntimeRig rig)
    {
        var settings = new BabyMonitorSettingsViewModel(rig.Store, rig.Player, rig.Runtime);
        await settings.AppearingAsync();
        return settings;
    }

    [Fact]
    public async Task Changing_the_auto_stop_time_while_monitoring_moves_the_running_runs_stop()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { AutoStopAt = new TimeOnly(7, 30) };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.PassAsync(TimeSpan.FromMinutes(5));

        var settings = await OpenSettingsAsync(rig);
        settings.AutoStopTime = new TimeSpan(7, 10, 0);

        await rig.PassAsync(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active, "one second before the new time");

        await rig.PassAsync(TimeSpan.FromSeconds(1));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Off);
        rig.View(profile.Id).LastStop.Should().Be(StopReason.AutoStop);
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.AutoStop, "07:10").Title);
    }

    [Fact]
    public async Task Turning_auto_stop_off_while_monitoring_keeps_the_run_going_past_the_old_time()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { AutoStopAt = new TimeOnly(7, 30) };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        var settings = await OpenSettingsAsync(rig);
        settings.AutoStopEnabled = false;
        await rig.PassAsync(TimeSpan.FromHours(1));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task An_auto_stop_time_set_during_a_run_that_is_already_past_today_stops_the_run_tomorrow()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.PassAsync(TimeSpan.FromMinutes(20));

        var settings = await OpenSettingsAsync(rig);
        settings.AutoStopTime = new TimeSpan(7, 10, 0);
        settings.AutoStopEnabled = true;

        await rig.PassAsync(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(50) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active, "the time is measured from the change, like the first arming from the start");

        await rig.PassAsync(TimeSpan.FromSeconds(1));
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Off);
        rig.View(profile.Id).LastStop.Should().Be(StopReason.AutoStop);
    }

    [Fact]
    public async Task An_auto_stop_change_that_lands_while_the_run_is_starting_wins_over_the_value_the_start_read()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { AutoStopAt = new TimeOnly(7, 30) };
        var profile = RuntimeRig.Profile();
        var settings = await OpenSettingsAsync(rig);
        rig.Store.AfterNextSettingsRead = () => settings.AutoStopTime = new TimeSpan(7, 10, 0);

        await rig.StartAsync(profile);
        await rig.PassAsync(TimeSpan.FromMinutes(10));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Off, "the start read 07:30 before the change to 07:10 reached the run");
        rig.View(profile.Id).LastStop.Should().Be(StopReason.AutoStop);
    }

    [Fact]
    public async Task An_auto_stop_time_already_past_today_waits_for_tomorrow()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 8, 0, 0, TimeSpan.Zero));
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { AutoStopAt = new TimeOnly(7, 30) };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.PassAsync(TimeSpan.FromHours(2));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task Without_an_auto_stop_time_nothing_stops_the_run()
    {
        using var rig = new RuntimeRig(new DateTimeOffset(2026, 10, 8, 7, 0, 0, TimeSpan.Zero));
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);

        await rig.PassAsync(TimeSpan.FromHours(1));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task The_still_on_reminder_comes_every_twelve_hours_of_a_run()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());
        var reminder = BabyMonitorCopy.Notice(RuntimeNotice.StillOn).Title;
        var reminders = () => rig.Notifier.Infos.Count(info => info.Title == reminder);
        var step = TimeSpan.FromSeconds(20);

        await rig.PassAsync(TimeSpan.FromHours(12) - TimeSpan.FromSeconds(30), step);
        reminders().Should().Be(0);

        await rig.PassAsync(TimeSpan.FromMinutes(1), step);
        reminders().Should().Be(1);

        await rig.PassAsync(TimeSpan.FromHours(12), step);
        reminders().Should().Be(2);
    }

    [Fact]
    public async Task The_dead_man_firing_in_a_live_process_posts_the_problem_notification_alerting_and_never_plays_or_rearms()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var armed = rig.DeadMan.Armed.Count;

        await rig.Runtime.OnDeadManFiredAsync();
        await rig.Runtime.WhenIdleAsync();

        rig.Notifier.ProblemPosts[0].Alert.Should().BeTrue();
        rig.Notifier.ProblemPosts[0].Content.Title.Should().Be(BabyMonitorCopy.DeadManProblem.Title);
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.ConnectionLost);
        rig.Player.Plays.Should().BeEmpty();
        rig.DeadMan.Armed.Count.Should().Be(armed, "the next contact re-arms it, not the firing");
    }

    [Fact]
    public async Task The_dead_man_posts_silently_when_every_live_profile_has_already_chimed_for_a_lost_server()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure));
        await rig.PassAsync(TimeSpan.FromSeconds(80));
        rig.Api.HeartbeatOverride = null;
        await rig.PassAsync(TimeSpan.FromSeconds(60));
        rig.Notifier.ProblemCancels.Should().BeGreaterThan(0, "the loss cleared three minutes before");
        rig.View(profile.Id).LossLatch.Should().Contain(LossKind.NoServer);
        var posts = rig.Notifier.ProblemPosts.Count;

        await rig.Runtime.OnDeadManFiredAsync();
        await rig.Runtime.WhenIdleAsync();

        rig.Notifier.ProblemPosts.Skip(posts).First().Alert.Should().BeFalse("a reappearing problem is posted silently");
    }

    [Fact]
    public async Task The_dead_man_posts_within_a_second_of_real_time_even_while_an_effect_is_wedged()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Notifier.WedgeAlarm = new ManualResetEventSlim(false);
        rig.Updates.RaiseBabyMonitor(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        rig.Notifier.WedgeReached.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the alarm post is wedged inside the effect stage");

        await rig.Runtime.OnDeadManFiredAsync().WaitAsync(TimeSpan.FromSeconds(1));

        rig.Notifier.ProblemPosts.Should().ContainSingle();
        rig.Notifier.WedgeAlarm.Set();
        await rig.Runtime.WhenIdleAsync();
    }

    [Fact]
    public async Task The_problem_of_a_fired_dead_man_clears_at_the_next_successful_contact_and_rearms_the_switch()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.Runtime.OnDeadManFiredAsync();
        await rig.Runtime.WhenIdleAsync();

        await rig.PassAsync(TimeSpan.FromSeconds(30));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
        rig.Notifier.ProblemCancels.Should().Be(1);
        rig.DeadMan.Current.Should().Be(rig.Clock.GetUtcNow() + BabyMonitorRuntime.DeadManLead);
    }

    [Fact]
    public async Task The_dead_man_firing_in_a_process_with_no_live_session_ends_the_stored_run_with_one_notice_and_no_sound()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var session = Guid.NewGuid();
        rig.Store.Running = [new BabyMonitorRunningEntry(profile, "Nursery", session, 2)];

        await rig.Runtime.OnDeadManFiredAsync();

        rig.Api.Ends.Should().Equal([(profile, session)]);
        rig.Store.Running.Should().BeEmpty();
        rig.DeadMan.Disarms.Should().BeGreaterThan(0);
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.StoppedWhileClosed).Title);
        rig.Player.Plays.Should().BeEmpty();
        rig.Notifier.ProblemPosts.Should().BeEmpty();
    }

    private static async Task GivesUpAfterTheTailAsync(RuntimeRig rig, Task running)
    {
        await rig.WhenTimerAsync(BabyMonitorRuntime.NetworkTailBudget);

        rig.Clock.Advance(BabyMonitorRuntime.NetworkTailBudget - TimeSpan.FromSeconds(1));
        running.IsCompleted.Should().BeFalse("a hung network call is held until its budget is spent");
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_dead_man_in_a_fresh_process_posts_its_notice_while_the_server_delete_never_answers()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var session = Guid.NewGuid();
        rig.Store.Running = [new BabyMonitorRunningEntry(profile, "Nursery", session, 2)];
        rig.Api.EndGate = Gate().Task;

        var firing = rig.Runtime.OnDeadManFiredAsync();

        await rig.UntilAsync(() => rig.Api.Ends.Count == 1, "the delete began");
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.StoppedWhileClosed).Title);
        rig.Notifier.Cancelled.Should().Equal([(profile, 2)]);
        rig.Store.Running.Should().BeEmpty();
        rig.DeadMan.Disarms.Should().BeGreaterThan(0);
        firing.IsCompleted.Should().BeFalse("the delete is still hanging");
        await GivesUpAfterTheTailAsync(rig, firing);
    }

    [Fact]
    public async Task Reconciling_orphans_at_start_up_posts_its_notice_while_the_server_delete_never_answers()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "Nursery", Guid.NewGuid(), 1)];
        rig.Api.EndGate = Gate().Task;

        var reconciling = rig.Runtime.ReconcileOrphansAsync();

        await rig.UntilAsync(() => rig.Api.Ends.Count == 1, "the delete began");
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.Orphaned).Title);
        await GivesUpAfterTheTailAsync(rig, reconciling);
    }

    [Fact]
    public async Task A_second_reconcile_does_not_wait_for_the_first_ones_hanging_delete()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "Nursery", Guid.NewGuid(), 1)];
        rig.Api.EndGate = Gate().Task;
        var first = rig.Runtime.ReconcileOrphansAsync();
        await rig.UntilAsync(() => rig.Api.Ends.Count == 1, "the delete began");

        await rig.Runtime.ReconcileOrphansAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await GivesUpAfterTheTailAsync(rig, first);
    }

    [Fact]
    public async Task Ok_from_the_notification_of_a_dead_process_takes_it_down_while_the_acknowledge_never_answers()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var hung = Gate();
        rig.Api.AcknowledgeOverride = (_, _) => hung.Task.ContinueWith(_ => ApiOutcomeKind.Ok);

        var acting = rig.Runtime.HandleNotificationActionAsync(profile, 3, BabyMonitorNotificationAction.Acknowledge, Guid.NewGuid());

        await rig.UntilAsync(() => rig.Notifier.Cancelled.Count == 1, "the notification went before the call finished");
        acting.IsCompleted.Should().BeFalse("the acknowledge is still hanging");
        await GivesUpAfterTheTailAsync(rig, acting);
    }

    [Fact]
    public async Task Stop_all_withdraws_every_notification_while_a_server_delete_never_answers()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile());
        rig.Api.EndGate = Gate().Task;

        var stopping = rig.Runtime.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3));

        await rig.UntilAsync(() => rig.Notifier.CancelAllCalls > 0, "the sweep ran before the wait for the delete");
        await rig.WhenTimerAsync(TimeSpan.FromSeconds(3));
        stopping.IsCompleted.Should().BeFalse("the delete is still hanging");

        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));

        stopping.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task The_dead_man_firing_with_nothing_running_does_nothing()
    {
        using var rig = new RuntimeRig();

        await rig.Runtime.OnDeadManFiredAsync();

        rig.Player.Plays.Should().BeEmpty();
        rig.Notifier.Alarms.Should().BeEmpty();
        rig.Notifier.Infos.Should().BeEmpty();
        rig.DeadMan.Armed.Should().BeEmpty("there is nothing to watch, so there is nothing to re-arm");
    }

    [Fact]
    public async Task Reconciling_ends_the_sessions_of_a_dead_process_and_tells_the_user()
    {
        using var rig = new RuntimeRig();
        var first = new BabyMonitorRunningEntry(Guid.NewGuid(), "One", Guid.NewGuid(), 1);
        var second = new BabyMonitorRunningEntry(Guid.NewGuid(), "Two", null, 2);
        rig.Store.Running = [first, second];

        await rig.Runtime.ReconcileOrphansAsync();

        rig.Api.Ends.Should().Equal([(first.ProfileId, first.SessionId!.Value)], "a start that never answered has no session to end");
        rig.Store.Running.Should().BeEmpty();
        rig.Notifier.Cancelled.Should().BeEquivalentTo([(first.ProfileId, 1), (second.ProfileId, 2)]);
        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.Orphaned).Title);
        rig.DeadMan.Disarms.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Reconciling_leaves_a_live_profile_alone()
    {
        using var rig = new RuntimeRig();
        var live = RuntimeRig.Profile("Live");
        await rig.StartAsync(live);
        var orphan = new BabyMonitorRunningEntry(Guid.NewGuid(), "Orphan", Guid.NewGuid(), 3);
        rig.Store.Running = [.. rig.Store.Running, orphan];

        await rig.Runtime.ReconcileOrphansAsync();

        rig.Api.Ends.Should().Equal([(orphan.ProfileId, orphan.SessionId!.Value)]);
        rig.Store.Running.Select(entry => entry.ProfileId).Should().Equal(live.Id);
        rig.DeadMan.Current.Should().NotBeNull("a live run keeps its dead-man alarm");
    }

    [Fact]
    public async Task Reconciling_with_nothing_stored_says_nothing()
    {
        using var rig = new RuntimeRig();

        await rig.Runtime.ReconcileOrphansAsync();

        rig.Notifier.Infos.Should().BeEmpty();
        rig.Api.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_boot_with_a_stored_run_says_the_phone_restarted_and_forgets_the_run()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "One", Guid.NewGuid(), 1)];

        await rig.Runtime.OnBootCompletedAsync();

        rig.Notifier.Infos.Should().ContainSingle(info => info.Title == BabyMonitorCopy.Notice(RuntimeNotice.Rebooted).Title);
        rig.Store.Running.Should().BeEmpty();
    }

    [Fact]
    public async Task A_boot_with_nothing_stored_says_nothing()
    {
        using var rig = new RuntimeRig();

        await rig.Runtime.OnBootCompletedAsync();

        rig.Notifier.Infos.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_with_a_stored_run_says_reeve_was_updated_once_forgets_the_run_and_starts_nothing()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "One", Guid.NewGuid(), 1)];

        await rig.Runtime.OnPackageReplacedAsync();

        var expected = BabyMonitorCopy.Notice(RuntimeNotice.Updated);
        rig.Notifier.Infos.Should().ContainSingle().Which.Should().Be((expected.Title, expected.Body));
        rig.Notifier.StopInfos.Should().HaveCount(1, "it is a stop notice, so the next start withdraws it");
        rig.Store.Running.Should().BeEmpty();
        rig.Runtime.Snapshot.Should().BeEmpty();
        rig.Api.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_with_nothing_stored_says_nothing()
    {
        using var rig = new RuntimeRig();

        await rig.Runtime.OnPackageReplacedAsync();

        rig.Notifier.Infos.Should().BeEmpty();
    }

    [Fact]
    public async Task Starting_a_session_withdraws_the_stop_notices_and_nothing_else()
    {
        using var rig = new RuntimeRig();

        await rig.StartAsync(RuntimeRig.Profile("One"));

        rig.Notifier.StopNoticeCancels.Should().BeGreaterThan(0);
        rig.Notifier.CancelAllCalls.Should().Be(0, "alarms and the problem notification are not stop notices");
        rig.Notifier.Cancelled.Should().BeEmpty();
        rig.Notifier.ProblemCancels.Should().Be(0);
    }

    [Fact]
    public async Task Starting_a_profile_that_already_runs_leaves_the_stop_notices_alone()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile("One");
        await rig.StartAsync(profile);
        var before = rig.Notifier.StopNoticeCancels;

        await rig.StartAsync(profile);

        rig.Notifier.StopNoticeCancels.Should().Be(before, "nothing new started, so the earlier notices are still the news");
    }

    [Fact]
    public async Task An_update_broadcast_after_a_start_in_the_new_process_leaves_the_live_run_alone()
    {
        using var rig = new RuntimeRig();
        await rig.StartAsync(RuntimeRig.Profile("One"));
        rig.Store.Running.Should().NotBeEmpty();

        await rig.Runtime.OnPackageReplacedAsync();

        rig.Notifier.StopInfos.Should().BeEmpty("a session is watching, so 'stopped' would be false");
        rig.Store.Running.Should().NotBeEmpty("an erased set makes a later kill silent");
    }

    [Fact]
    public async Task An_update_broadcast_racing_the_start_up_cleanup_gives_one_notice()
    {
        using var rig = new RuntimeRig();
        rig.Store.Running = [new BabyMonitorRunningEntry(Guid.NewGuid(), "One", null, 1)];
        var gate = new TaskCompletionSource();
        rig.Store.RunningReadGate = gate.Task;

        var onStart = rig.Runtime.ReconcileOrphansAsync();
        var replaced = rig.Runtime.OnPackageReplacedAsync();
        gate.SetResult();
        await Task.WhenAll(onStart, replaced);

        rig.Notifier.StopInfos.Should().HaveCount(1);
    }

    [Fact]
    public async Task An_update_during_a_ring_withdraws_the_alarm_notification_and_disarms_the_dead_man()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        rig.Store.Running = [new BabyMonitorRunningEntry(profile, "One", null, 2)];

        await rig.Runtime.OnPackageReplacedAsync();

        rig.Notifier.Cancelled.Should().Contain((profile, 2));
        rig.DeadMan.Disarms.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_update_leaves_the_stored_entry_of_a_live_profile_when_another_one_is_gone()
    {
        using var rig = new RuntimeRig();
        var live = RuntimeRig.Profile("Live");
        await rig.StartAsync(live);
        var gone = new BabyMonitorRunningEntry(Guid.NewGuid(), "Gone", null, 2);
        rig.Store.Running = [.. rig.Store.Running, gone];

        await rig.Runtime.OnPackageReplacedAsync();

        rig.Store.Running.Should().ContainSingle().Which.ProfileId.Should().Be(live.Id);
        rig.Notifier.StopInfos.Should().HaveCount(1);
    }

    [Fact]
    public async Task Starting_one_profile_keeps_the_stop_notice_while_another_profile_of_the_previous_run_is_off()
    {
        using var rig = new RuntimeRig();
        var first = RuntimeRig.Profile("A");
        var second = RuntimeRig.Profile("B");
        rig.Store.LastRun = [first.Id, second.Id];

        await rig.StartAsync(second);
        rig.Notifier.StopNoticeCancels.Should().Be(0);

        await rig.StartAsync(first);
        rig.Notifier.StopNoticeCancels.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_profile_of_the_previous_run_that_no_longer_exists_does_not_keep_the_stop_notice()
    {
        using var rig = new RuntimeRig();
        var remaining = RuntimeRig.Profile("A");
        rig.Store.LastRun = [remaining.Id, Guid.NewGuid()];

        await rig.StartAmongAsync([remaining.Id], remaining);

        rig.Notifier.StopNoticeCancels.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Ok_from_the_notification_of_a_dead_process_waits_for_the_session_before_acknowledging()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var episode = Guid.NewGuid();
        rig.Session.IsAuthenticated = false;
        var acknowledgesWhenSessionResolved = -1;
        rig.Session.OnInitialize = () =>
        {
            acknowledgesWhenSessionResolved = rig.Api.Acknowledges.Count;
            rig.Session.IsAuthenticated = true;
        };

        await rig.Runtime.HandleNotificationActionAsync(profile, 3, BabyMonitorNotificationAction.Acknowledge, episode);

        acknowledgesWhenSessionResolved.Should().Be(0);
        rig.Api.Acknowledges.Should().Equal([(profile, episode)]);
    }

    [Fact]
    public async Task A_session_probe_that_never_answers_gives_up_before_the_network_tail_is_spent()
    {
        using var rig = new RuntimeRig();
        rig.Session.IsAuthenticated = false;
        rig.Session.InitializeBlocker = token => Task.Delay(Timeout.Infinite, token);

        var startedAt = rig.Clock.GetUtcNow();

        var running = rig.Runtime.HandleNotificationActionAsync(Guid.NewGuid(), 3, BabyMonitorNotificationAction.Acknowledge, Guid.NewGuid());
        await rig.WhenTimerAsync(BabyMonitorRuntime.SessionResolveBudget).WaitAsync(TimeSpan.FromSeconds(10));
        rig.Clock.Advance(BabyMonitorRuntime.SessionResolveBudget);
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        (rig.Clock.GetUtcNow() - startedAt).Should().BeLessThan(BabyMonitorRuntime.NetworkTailBudget,
            "the probe stops while the tail still has time for the call it guards");
        rig.Api.Acknowledges.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_session_a_dead_process_sends_neither_the_ok_nor_the_orphan_deletes_but_still_cleans_up_locally()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var orphan = new BabyMonitorRunningEntry(Guid.NewGuid(), "Orphan", Guid.NewGuid(), 2);
        rig.Store.Running = [orphan];
        rig.Session.IsAuthenticated = false;

        await rig.Runtime.HandleNotificationActionAsync(profile, 3, BabyMonitorNotificationAction.Acknowledge, Guid.NewGuid());
        await rig.Runtime.ReconcileOrphansAsync();

        rig.Session.InitializeCalls.Should().BeGreaterThan(0);
        rig.Api.Acknowledges.Should().BeEmpty();
        rig.Api.Ends.Should().BeEmpty();
        rig.Notifier.Cancelled.Should().Contain((profile, 3));
        rig.Store.Running.Should().BeEmpty();
    }

    [Fact]
    public async Task Ok_from_the_notification_of_a_dead_process_acknowledges_directly_and_takes_down_that_slot_only()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        var episode = Guid.NewGuid();
        var entry = new BabyMonitorRunningEntry(profile, "Nursery", Guid.NewGuid(), 3);
        rig.Store.Running = [entry];

        await rig.Runtime.HandleNotificationActionAsync(profile, 3, BabyMonitorNotificationAction.Acknowledge, episode);

        rig.Api.Acknowledges.Should().Equal([(profile, episode)]);
        rig.Notifier.Cancelled.Should().Equal([(profile, 3)]);
        rig.Api.Ends.Should().BeEmpty("the orphans are the reconcile's job");
        rig.Store.Running.Should().Equal(entry);
        rig.Player.StopCalls.Should().Be(0);
    }

    [Fact]
    public async Task Ok_from_a_notification_whose_acknowledge_throws_still_takes_it_down()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();
        rig.Api.AcknowledgeOverride = (_, _) => throw new HttpRequestException("offline");

        await rig.Runtime.HandleNotificationActionAsync(profile, 1, BabyMonitorNotificationAction.Acknowledge, Guid.NewGuid());

        rig.Notifier.Cancelled.Should().Equal([(profile, 1)]);
    }

    [Fact]
    public async Task An_action_on_a_stopped_profiles_notification_leaves_another_profiles_ring_and_its_notification_alone()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one);
        await rig.Runtime.StopAsync(one.Id);
        await rig.StartAsync(two);
        await rig.HubAsync(rig.Message(two.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        var slotOfTwo = rig.Notifier.Alarms[0].Slot;
        slotOfTwo.Should().Be(1, "two now holds the slot one used");
        rig.Notifier.Cancelled.Clear();

        await rig.Runtime.HandleNotificationActionAsync(one.Id, 1, BabyMonitorNotificationAction.Acknowledge, null);

        rig.Player.IsPlaying.Should().BeTrue();
        rig.Player.StopCalls.Should().Be(0);
        rig.Notifier.Cancelled.Should().BeEmpty("that slot is two's now");
        rig.View(two.Id).Phase.Should().Be(MonitorPhase.Alarming);
    }

    [Fact]
    public async Task A_profile_stopped_while_another_inputs_effects_are_still_applying_does_not_leave_its_notification_behind()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one);
        await rig.StartAsync(two);
        await rig.HubAsync(rig.Message(two.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        var slotOfTwo = rig.Notifier.Alarms.Single().Slot;
        slotOfTwo.Should().NotBe(1, "one holds the lowest slot, so a stop of two cannot look like the default slot");
        rig.Notifier.WedgeAlarm = new ManualResetEventSlim(false);
        rig.Updates.RaiseBabyMonitor(rig.Message(one.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        rig.Notifier.WedgeReached.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("one's alarm post is wedged inside the effect stage");

        var stop = rig.Runtime.StopAsync(two.Id);
        rig.View(two.Id).Phase.Should().Be(MonitorPhase.Off, "the stop is queued behind one's effects with its snapshot already published");

        rig.Notifier.WedgeAlarm.Set();
        await stop;
        await rig.Runtime.WhenIdleAsync();

        rig.Notifier.Cancelled.Should().Contain((two.Id, slotOfTwo));
    }

    [Fact]
    public async Task Notification_actions_on_a_live_profile_go_through_its_session()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var episode = Guid.NewGuid();
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));

        await rig.Runtime.HandleNotificationActionAsync(profile.Id, 1, BabyMonitorNotificationAction.Acknowledge, episode);
        await rig.Runtime.WhenIdleAsync();

        rig.Api.Acknowledges.Should().Equal([(profile.Id, episode)]);
        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Active);
    }

    [Fact]
    public async Task An_unrecognised_action_on_a_live_profiles_notification_changes_nothing()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        await rig.Runtime.HandleNotificationActionAsync(profile.Id, 1, null, Guid.NewGuid());

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Alarming);
        rig.Notifier.Cancelled.Should().BeEmpty();
        rig.Api.Acknowledges.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unrecognised_action_on_the_notification_of_a_dead_process_takes_it_down_and_acknowledges_nothing()
    {
        using var rig = new RuntimeRig();
        var profile = Guid.NewGuid();

        await rig.Runtime.HandleNotificationActionAsync(profile, 3, null, Guid.NewGuid());

        rig.Notifier.Cancelled.Should().Equal([(profile, 3)]);
        rig.Api.Acknowledges.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Acknowledge")]
    [InlineData("IAmGoing")]
    public void The_acknowledge_button_reads_under_its_current_and_its_older_name(string name)
    {
        BabyMonitorNotificationActions.Parse(name).Should().Be(BabyMonitorNotificationAction.Acknowledge);
    }

    [Theory]
    [InlineData("Mute")]
    [InlineData("Open")]
    [InlineData("")]
    [InlineData(null)]
    public void A_button_name_this_build_does_not_know_reads_as_none(string? name)
    {
        BabyMonitorNotificationActions.Parse(name).Should().BeNull();
    }

    [Fact]
    public async Task Platform_ports_that_throw_do_not_stop_the_session()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        rig.Wake.ThrowOnAcquire = true;
        rig.DeadMan.ThrowOnArm = true;
        rig.Notifier.ThrowOnShow = true;
        await rig.StartAsync(profile);

        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));

        rig.View(profile.Id).Phase.Should().Be(MonitorPhase.Alarming);
        rig.Player.Plays.Should().NotBeEmpty("the sound still plays when the notification cannot be posted");

        var heartbeats = rig.Api.HeartbeatCount;
        await rig.PassAsync(TimeSpan.FromSeconds(30));
        rig.Api.HeartbeatCount.Should().BeGreaterThan(heartbeats, "the loop outlives the throwing ports");
    }

    private static Task<ApiOutcome<BabyMonitorStateResponse>> Never() => new TaskCompletionSource<ApiOutcome<BabyMonitorStateResponse>>().Task;

    [Fact]
    public async Task The_problem_notification_alerts_for_the_first_profile_only_and_follows_the_losses_until_none_is_left()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        await rig.StartAsync(one, two);
        var down = ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure);
        rig.Api.HeartbeatOverride = (id, _) => Task.FromResult(id == one.Id ? down : ApiOutcome<BabyMonitorStateResponse>.Ok(rig.Api.StateFor(id)));
        await rig.PassAsync(TimeSpan.FromSeconds(70));
        rig.Notifier.ProblemPosts.Should().ContainSingle().Which.Alert.Should().BeTrue();

        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(down);
        await rig.PassAsync(TimeSpan.FromSeconds(70));
        rig.Notifier.ProblemPosts.Should().HaveCount(2);
        rig.Notifier.ProblemPosts[1].Alert.Should().BeFalse("a second loss updates it silently");
        rig.Notifier.ProblemPosts[1].Content.Items.Should().HaveCount(2);

        rig.Api.HeartbeatOverride = (id, _) => Task.FromResult(id == one.Id ? down : ApiOutcome<BabyMonitorStateResponse>.Ok(rig.Api.StateFor(id)));
        await rig.PassAsync(TimeSpan.FromSeconds(20));
        rig.Notifier.ProblemPosts[^1].Content.Items.Should().ContainSingle();
        rig.Notifier.ProblemPosts[^1].Alert.Should().BeFalse();
        rig.Notifier.ProblemCancels.Should().Be(0);

        rig.Api.HeartbeatOverride = null;
        await rig.PassAsync(TimeSpan.FromSeconds(20));
        rig.Notifier.ProblemCancels.Should().Be(1);
    }

    [Fact]
    public async Task A_tick_that_crosses_the_link_loss_bound_with_no_request_to_issue_still_posts_the_problem()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var hung = new TaskCompletionSource<ApiOutcome<BabyMonitorStateResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Api.HeartbeatOverride = (_, _) => hung.Task;

        async Task SpinAsync(TimeSpan span)
        {
            for (var left = span; left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(1))
            {
                rig.Clock.Advance(TimeSpan.FromSeconds(1));
                await rig.Runtime.WhenTickIdleAsync();
            }
        }

        await SpinAsync(TimeSpan.FromSeconds(31));
        await SpinAsync(MonitorTimings.Default.LinkLossAfter - TimeSpan.FromSeconds(31 + 12));
        rig.Notifier.ProblemPosts.Should().BeEmpty();
        await SpinAsync(TimeSpan.FromSeconds(20));
        await rig.UntilAsync(() => rig.Notifier.ProblemPosts.Count > 0, "the problem was posted");

        rig.Notifier.ProblemPosts.Should().ContainSingle("the request is still in flight, and the loss is shown anyway");

        hung.SetResult(ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure));
        await rig.Runtime.WhenIdleAsync();
    }

    [Fact]
    public async Task The_same_loss_coming_back_within_the_latch_window_is_posted_silently_and_after_it_alerts_again()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var down = ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.NetworkFailure);

        async Task LoseAndRecoverAsync()
        {
            rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(down);
            await rig.PassAsync(TimeSpan.FromSeconds(80));
            rig.Api.HeartbeatOverride = null;
            await rig.PassAsync(TimeSpan.FromSeconds(20));
        }

        await LoseAndRecoverAsync();
        rig.Notifier.ProblemPosts.Should().ContainSingle().Which.Alert.Should().BeTrue();

        await LoseAndRecoverAsync();
        rig.Notifier.ProblemPosts.Should().HaveCount(2);
        rig.Notifier.ProblemPosts[1].Alert.Should().BeFalse();

        await rig.PassAsync(MonitorTimings.Default.ProblemLatchClearAfter + TimeSpan.FromSeconds(30));
        await LoseAndRecoverAsync();
        rig.Notifier.ProblemPosts.Should().HaveCount(3);
        rig.Notifier.ProblemPosts[2].Alert.Should().BeTrue();
    }

    [Fact]
    public async Task A_capped_episode_ring_keeps_its_notification_and_the_notification_goes_when_this_phone_answers_or_the_episode_ends_or_the_profile_stops()
    {
        async Task<(RuntimeRig Rig, BabyMonitorMyProfileResponse Profile, Guid Episode)> RingingAsync()
        {
            var rig = new RuntimeRig();
            var profile = RuntimeRig.Profile();
            var episode = Guid.NewGuid();
            await rig.StartAsync(profile);
            rig.Api.EpisodeFor = _ => rig.Episode(episode);
            await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
            return (rig, profile, episode);
        }

        var (capped, cappedProfile, _) = await RingingAsync();
        using (capped)
        {
            await capped.PassAsync(MonitorTimings.Default.RingCap + TimeSpan.FromSeconds(5));
            capped.View(cappedProfile.Id).Ring.Should().BeNull();
            capped.Notifier.Cancelled.Should().BeEmpty("an unanswered episode stays on screen after its ring is capped");
            capped.Player.IsPlaying.Should().BeFalse();
        }

        var (acked, ackedProfile, ackedEpisode) = await RingingAsync();
        using (acked)
        {
            await acked.HubAsync(acked.Message(ackedProfile.Id, BabyMonitorMessageKinds.Acknowledged, ackedEpisode, subject: "Jamie"));
            acked.Notifier.Cancelled.Should().BeEmpty("another phone's OK neither removes the notification nor stops the ring");
            acked.Player.IsPlaying.Should().BeTrue();

            await acked.Runtime.AcknowledgeAsync(ackedProfile.Id, ackedEpisode);
            acked.Notifier.Cancelled.Should().ContainSingle();
            acked.Player.IsPlaying.Should().BeFalse();
        }

        var (ended, endedProfile, endedEpisode) = await RingingAsync();
        using (ended)
        {
            await ended.HubAsync(ended.Message(endedProfile.Id, BabyMonitorMessageKinds.Ended, endedEpisode, reason: BabyMonitorReasons.Quiet));
            ended.Notifier.Cancelled.Should().ContainSingle();
        }

        var (stopped, stoppedProfile, _) = await RingingAsync();
        using (stopped)
        {
            await stopped.Runtime.StopAsync(stoppedProfile.Id);
            stopped.Notifier.Cancelled.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task A_scripted_night_of_failures_chimes_once_and_a_detection_still_rings()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var committed = rig.Clock.GetUtcNow();
        var down = ApiOutcome<BabyMonitorStateResponse>.Failed(ApiOutcomeKind.Unavailable);

        rig.Api.HeartbeatOverride = (_, _) => Task.FromResult(down);
        await rig.PassAsync(5 * Minute);
        rig.Api.HeartbeatOverride = (id, _) => Task.FromResult(ApiOutcome<BabyMonitorStateResponse>.Ok(
            new BabyMonitorStateResponse(id, rig.Clock.GetUtcNow(), null, null, [], []) { EvaluatorLastCommittedAtUtc = committed }));
        await rig.PassAsync(5 * Minute);
        rig.Api.HeartbeatOverride = null;
        rig.Api.HealthFor = _ => ["camera-offline"];
        await rig.PassAsync(5 * Minute);
        await rig.Runtime.OnDeadManFiredAsync();
        await rig.PassAsync(Minute);

        rig.Player.Plays.Should().ContainSingle().Which.Settings.Sound.Should().Be(AlarmSound.Chime);
        rig.Notifier.ProblemPosts.Should().NotBeEmpty();

        rig.Api.HealthFor = _ => [];
        await rig.HubAsync(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        rig.Player.Plays.Should().HaveCount(2);
        rig.Player.Plays[^1].Settings.Sound.Should().Be(AlarmSound.SystemAlarm);
    }

    [Theory]
    [InlineData(AlarmStyle.SoundAndVibration)]
    [InlineData(AlarmStyle.VibrationOnly)]
    public async Task Broken_monitoring_chimes_for_twenty_seconds_at_the_phones_level_and_style(AlarmStyle style)
    {
        using var rig = new RuntimeRig();
        rig.Store.Settings = BabyMonitorPhoneSettings.Default with { Style = style, Sound = AlarmSound.Pulse, VolumePercent = 40 };
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Api.HealthFor = _ => [BabyMonitorReasons.NotListening];

        await rig.PassAsync(6 * Minute);

        var play = rig.Player.Plays.Should().ContainSingle().Subject;
        play.Settings.Should().Match<BabyMonitorPhoneSettings>(s => s.Sound == AlarmSound.Chime && s.Style == style && s.VolumePercent == 40);
        play.MaxDuration.Should().Be(MonitorTimings.Default.LossRingCap);
        var post = rig.Notifier.AlarmPosts.Should().ContainSingle().Subject;
        post.Alert.Should().BeTrue();
        post.Content.Kind.Should().Be(RingKind.Lost);
        rig.Notifier.Cancelled.Should().ContainSingle("the ring is over, and the problem notification stays");
        rig.Notifier.ProblemCancels.Should().Be(0);
        rig.Player.IsPlaying.Should().BeFalse();
    }

    [Fact]
    public async Task The_ring_for_broken_monitoring_follows_a_change_of_the_setting_during_the_run()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Store.Settings = rig.Store.Settings with { RingWhenBroken = false };
        rig.Api.HealthFor = _ => [BabyMonitorReasons.CameraOffline];

        await rig.PassAsync(20 * Minute);
        rig.Player.Plays.Should().BeEmpty();

        rig.Store.Settings = rig.Store.Settings with { RingWhenBroken = true };
        await rig.PassAsync(Minute);
        rig.Player.Plays.Should().ContainSingle();
    }

    [Fact]
    public async Task Rooms_that_fail_together_give_one_ring_that_names_them_and_a_room_that_fails_later_gives_its_own()
    {
        using var rig = new RuntimeRig();
        var one = RuntimeRig.Profile("One");
        var two = RuntimeRig.Profile("Two");
        var three = RuntimeRig.Profile("Three");
        await rig.StartAsync(one, two, three);
        rig.Api.HealthFor = id => id == one.Id ? [BabyMonitorReasons.CameraOffline] : [];
        await rig.PassAsync(Minute);
        rig.Api.HealthFor = id => id == one.Id ? [BabyMonitorReasons.CameraOffline] : id == two.Id ? [BabyMonitorReasons.NotListening] : [];

        await rig.PassAsync(8 * Minute);

        rig.Player.Plays.Should().ContainSingle();
        rig.Notifier.AlarmPosts.Should().ContainSingle().Which.Content.Body.Should().Contain("One").And.Contain("Two").And.NotContain("Three");

        rig.Api.HealthFor = _ => [BabyMonitorReasons.NotListening];
        await rig.PassAsync(6 * Minute);
        rig.Player.Plays.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_alarm_in_one_room_ends_the_loss_ring_of_another_and_its_ok_leaves_the_phone_silent()
    {
        using var rig = new RuntimeRig();
        var broken = RuntimeRig.Profile("Broken");
        var crying = RuntimeRig.Profile("Crying");
        await rig.StartAsync(broken, crying);
        rig.Api.HealthFor = id => id == broken.Id ? [BabyMonitorReasons.CameraOffline] : [];
        for (var waited = 0; waited < 40 && rig.View(broken.Id).Ring is null; waited++)
        {
            await rig.PassAsync(RuntimeRig.Step);
        }

        rig.View(broken.Id).Ring.Should().Be(RingKind.Lost);
        var episode = Guid.NewGuid();
        await rig.HubAsync(rig.Message(crying.Id, BabyMonitorMessageKinds.Alert, episode, 1));

        rig.View(broken.Id).Ring.Should().BeNull();
        rig.View(crying.Id).Ring.Should().Be(RingKind.Episode);
        rig.Player.Plays[^1].Settings.Sound.Should().Be(AlarmSound.SystemAlarm);
        rig.Player.IsPlaying.Should().BeTrue();

        await rig.Runtime.AcknowledgeAsync(crying.Id, episode);
        await rig.Runtime.WhenIdleAsync();
        rig.Player.IsPlaying.Should().BeFalse();
    }

    [Fact]
    public async Task A_loss_that_becomes_due_while_another_room_rings_waits_for_that_alarm()
    {
        using var rig = new RuntimeRig();
        var broken = RuntimeRig.Profile("Broken");
        var crying = RuntimeRig.Profile("Crying");
        await rig.StartAsync(broken, crying);
        rig.Store.Settings = rig.Store.Settings with { RingWhenBroken = false };
        rig.Api.HealthFor = id => id == broken.Id ? [BabyMonitorReasons.CameraOffline] : [];
        await rig.PassAsync(6 * Minute);
        var episode = Guid.NewGuid();
        await rig.HubAsync(rig.Message(crying.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        rig.Store.Settings = rig.Store.Settings with { RingWhenBroken = true };

        await rig.PassAsync(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));
        rig.Player.Plays.Should().ContainSingle().Which.Settings.Sound.Should().Be(AlarmSound.SystemAlarm);

        await rig.Runtime.AcknowledgeAsync(crying.Id, episode);
        await rig.PassAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        rig.Player.Plays[^1].Settings.Sound.Should().Be(AlarmSound.Chime);
    }

    [Fact]
    public async Task One_ok_on_the_notification_stops_the_ring_for_broken_monitoring()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        rig.Api.HealthFor = _ => [BabyMonitorReasons.NoPicture];
        for (var waited = 0; waited < 40 && !rig.Player.IsPlaying; waited++)
        {
            await rig.PassAsync(RuntimeRig.Step);
        }

        var shown = rig.Notifier.AlarmPosts.Should().ContainSingle().Subject.Content;
        await rig.Runtime.HandleNotificationActionAsync(shown.ProfileId, shown.Slot, BabyMonitorNotificationAction.Acknowledge, shown.EpisodeId);
        await rig.Runtime.WhenIdleAsync();

        rig.Player.IsPlaying.Should().BeFalse();
        rig.Notifier.Cancelled.Should().ContainSingle();
        rig.Api.Acknowledges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_ring_writes_the_heard_entry_and_a_restarted_phone_shows_the_same_episode_without_ringing()
    {
        var profile = RuntimeRig.Profile();
        var episode = Guid.NewGuid();
        using var first = new RuntimeRig();
        await first.StartAsync(profile);
        await first.HubAsync(first.Message(profile.Id, BabyMonitorMessageKinds.Alert, episode, 1));
        first.Store.Heard.Should().ContainSingle().Which.Should().Be(new BabyMonitorHeardEntry(profile.Id, episode, 1));

        using var restarted = new RuntimeRig(store: first.Store);
        restarted.Api.EpisodeFor = _ => restarted.Episode(episode);
        await restarted.StartAsync(profile);

        restarted.Player.Plays.Should().BeEmpty();
        var post = restarted.Notifier.AlarmPosts.Should().ContainSingle().Subject;
        post.Alert.Should().BeFalse();
        post.Content.EpisodeId.Should().Be(episode);
    }

    [Fact]
    public async Task A_stop_and_start_in_one_run_does_not_ring_the_same_episode_again_but_a_new_episode_rings_and_replaces_the_entry()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        var episode = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(episode);
        await rig.StartAsync(profile);
        rig.Player.Plays.Should().ContainSingle("a State showing an unheard episode rings");

        await rig.Runtime.StopAsync(profile.Id);
        await rig.StartAsync(profile);
        rig.Player.Plays.Should().ContainSingle("the same episode again after a Stop and Start");

        var next = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(next);
        await rig.PassAsync(TimeSpan.FromSeconds(35));

        rig.Player.Plays.Should().HaveCount(2);
        rig.Store.Heard.Should().ContainSingle().Which.EpisodeId.Should().Be(next);
    }

    [Fact]
    public async Task A_different_owner_forgets_what_the_previous_one_heard()
    {
        using var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        var episode = Guid.NewGuid();
        rig.Api.EpisodeFor = _ => rig.Episode(episode);
        rig.OwnedBy(Guid.NewGuid());
        await rig.StartAsync(profile);
        await rig.Runtime.EnsureOwnerAsync(Guid.NewGuid());
        rig.Store.Heard.Should().BeEmpty();

        await rig.StartAsync(profile);

        rig.Player.Plays.Should().HaveCount(2, "the new owner has not heard the episode");
    }

    [Fact]
    public async Task A_start_that_races_an_orphan_reconcile_keeps_its_running_entry()
    {
        using var rig = new RuntimeRig();
        var orphan = new BabyMonitorRunningEntry(Guid.NewGuid(), "Orphan", Guid.NewGuid(), 1);
        rig.Store.Running = [orphan];
        var gate = Gate();
        rig.Store.RunningReadGate = gate.Task;
        var reconcile = rig.Runtime.ReconcileOrphansAsync();
        var live = RuntimeRig.Profile("Live");
        var start = rig.Runtime.StartAsync([live], CancellationToken.None);

        rig.Store.RunningReadGate = null;
        gate.SetResult();
        await Task.WhenAll(reconcile, start);
        await rig.Runtime.WhenIdleAsync();

        rig.Store.Running.Select(entry => entry.ProfileId).Should().Equal(live.Id);
    }

    [Fact]
    public async Task Reconciling_cancels_the_problem_notification_when_nothing_is_live_and_says_nothing_without_orphans()
    {
        using var rig = new RuntimeRig();

        await rig.Runtime.ReconcileOrphansAsync();

        rig.Notifier.ProblemCancels.Should().Be(1);
        rig.Notifier.Infos.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disposed_runtime_hears_nothing_and_ticks_no_more()
    {
        var rig = new RuntimeRig();
        var profile = RuntimeRig.Profile();
        await rig.StartAsync(profile);
        var heartbeats = rig.Api.HeartbeatCount;

        rig.Runtime.Dispose();
        rig.Updates.RaiseBabyMonitor(rig.Message(profile.Id, BabyMonitorMessageKinds.Alert, Guid.NewGuid(), 1));
        rig.Clock.Advance(5 * Minute);
        await rig.Runtime.WhenIdleAsync();

        rig.Player.Plays.Should().BeEmpty();
        rig.Api.HeartbeatCount.Should().Be(heartbeats);
    }
}
