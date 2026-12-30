using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorRoomTests
{
    private static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(2, 10)]
    [InlineData(3, 15)]
    public async Task One_label_that_is_repeated_every_five_seconds_rings_every_member(int count, int windowSeconds)
    {
        var rig = new BabyMonitorRoomRig(count, TimeSpan.FromSeconds(windowSeconds));
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");

        for (var beat = 0; beat < count; beat++)
        {
            room.HearThatItListens(rig.Camera, "crying");
            await rig.RunAsync(room, BeatEvery);
        }

        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
        rig.KindsFor(rig.Sam).Should().Equal(BabyMonitorMessageKinds.Alert);
        room.State().Episode!.SoundClass.Should().Be("crying");
    }

    [Fact]
    public async Task The_same_sound_within_two_seconds_counts_once()
    {
        var rig = new BabyMonitorRoomRig(soundCount: 2, soundWindow: TimeSpan.FromSeconds(10));
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");

        room.Hear(rig.Camera, "crying", 0.9);
        room.HearThatItListens(rig.Camera, "Crying");
        room.State().Episode.Should().BeNull();

        await rig.RunAsync(room, TimeSpan.FromSeconds(3));
        room.Hear(rig.Camera, "crying", 0.9);
        room.State().Episode.Should().NotBeNull();
    }

    [Fact]
    public async Task A_sound_that_is_too_uncertain_does_not_hide_the_certain_one_after_it()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");

        room.Hear(rig.Camera, "crying", 0.2);
        room.State().Episode.Should().BeNull();
        room.Hear(rig.Camera, "crying", 0.9);

        room.State().Episode.Should().NotBeNull();
    }

    [Fact]
    public async Task Without_a_sign_that_somebody_listens_the_room_says_so_until_the_next_one_arrives()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;

        await rig.RunAsync(room, TimeSpan.FromMinutes(2), () => room.Heartbeat(session, rig.Alex));
        room.State().Health.Should().Contain(BabyMonitorReasons.NotListening);

        await rig.RunAsync(room, TimeSpan.FromSeconds(40), () =>
        {
            room.Heartbeat(session, rig.Alex);
            room.HearThatItListens(rig.Camera, null);
        });
        room.State().Health.Should().NotContain(BabyMonitorReasons.NotListening);
        rig.Sent.Should().BeEmpty("health is shown and never sent");
    }

    [Fact]
    public async Task An_alarm_is_sent_although_its_state_cannot_be_stored()
    {
        var rig = new BabyMonitorRoomRig { StorageFails = true };
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");

        room.Hear(rig.Camera, "crying", 0.9);
        await room.Settled;

        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
        room.State().Episode.Should().NotBeNull();
        rig.Log.Warnings.Should().ContainSingle(line => line.Contains("could not be stored"));
    }

    [Fact]
    public async Task A_phone_that_cannot_be_reached_does_not_hold_up_the_others_or_the_stored_state()
    {
        var rig = new BabyMonitorRoomRig();
        rig.Deliver = (userId, _) => userId == rig.Alex ? new TaskCompletionSource().Task : Task.CompletedTask;
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");

        room.Hear(rig.Camera, "crying", 0.9);
        rig.KindsFor(rig.Sam).Should().Equal(BabyMonitorMessageKinds.Alert);
        rig.Saves.Should().Be(0);
        rig.Time.Advance(BabyMonitorDelivery.SendLimit);
        await room.Settled;

        rig.Saved!.Episode.Should().NotBeNull();
    }

    [Fact]
    public async Task The_next_room_answers_with_the_stored_episode_and_an_acknowledged_one_does_not_ring_again()
    {
        var rig = new BabyMonitorRoomRig();
        var first = await rig.OpenAsync();
        first.StartSession(rig.Alex, "phone");
        first.Hear(rig.Camera, "crying", 0.9);
        var episode = first.State().Episode!.Id;
        first.Acknowledge(episode, rig.Alex).Should().BeTrue();
        await first.Settled;
        var before = rig.Sent.Length;

        var second = await rig.OpenAsync(rig.Saved);
        var answer = second.StartSession(rig.Alex, "phone").State!;
        second.Hear(rig.Camera, "crying", 0.9);
        await rig.RunAsync(second, TimeSpan.FromSeconds(30));

        answer.Episode!.Id.Should().Be(episode);
        answer.Episode.AcknowledgedBy.Should().Be(rig.Alex);
        rig.Sent.Length.Should().Be(before);
    }

    [Fact]
    public async Task A_stored_episode_that_went_quiet_meanwhile_ends_when_the_room_opens()
    {
        var rig = new BabyMonitorRoomRig();
        var first = await rig.OpenAsync();
        first.StartSession(rig.Alex, "phone");
        first.Hear(rig.Camera, "crying", 0.9);
        await first.Settled;
        rig.Time.Advance(TimeSpan.FromMinutes(10));

        var second = await rig.OpenAsync(rig.Saved);

        second.State().Episode.Should().BeNull();
        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert, BabyMonitorMessageKinds.Ended);
        rig.Saved!.Episode.Should().BeNull();
    }

    [Fact]
    public async Task An_episode_that_goes_on_is_stored_about_once_a_minute()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");
        room.Hear(rig.Camera, "crying", 0.9);
        await room.Settled;
        var afterAlarm = rig.Saves;

        await rig.RunAsync(room, TimeSpan.FromMinutes(3), () => room.HearThatItListens(rig.Camera, "crying"));

        (rig.Saves - afterAlarm).Should().BeInRange(2, 4);
        (rig.Time.GetUtcNow() - rig.Saved!.Episode!.LastActivityAt).Should().BeLessThan(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Without_a_session_the_room_falls_asleep_and_a_sound_does_nothing()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();

        var goesOn = await rig.RunAsync(room, TimeSpan.FromSeconds(rig.Options.SessionTtlSeconds + 1));
        room.Hear(rig.Camera, "crying", 0.9);

        goesOn.Should().BeFalse();
        room.State().Episode.Should().BeNull();
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_room_that_just_opened_rings_before_the_phones_have_come_back()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();

        room.Hear(rig.Camera, "crying", 0.9);

        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
    }

    [Fact]
    public async Task Motion_that_lasts_rings_and_a_failed_motion_read_leaves_the_sound_working()
    {
        var rig = new BabyMonitorRoomRig(motion: true);
        rig.Motion.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new HashSet<Guid> { rig.Camera });
        var moving = await rig.OpenAsync();
        moving.StartSession(rig.Alex, "phone");
        await rig.RunAsync(moving, TimeSpan.FromSeconds(10));
        rig.Sent.Should().Contain(item => item.UserId == rig.Alex && item.Message.Kind == BabyMonitorMessageKinds.Alert && item.Message.Trigger == BabyMonitorTriggers.Motion);

        var broken = new BabyMonitorRoomRig(motion: true);
        broken.Motion.ReadCountedAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlySet<Guid>>>(_ => throw new TimeoutException());
        var room = await broken.OpenAsync();
        room.StartSession(broken.Alex, "phone");
        await broken.RunAsync(room, TimeSpan.FromSeconds(10));
        broken.Sent.Should().BeEmpty();
        room.Hear(broken.Camera, "crying", 0.9);
        broken.KindsFor(broken.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
    }

    [Fact]
    public async Task A_camera_that_is_away_and_a_picture_that_fails_are_named_and_clear_again()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;
        void Listen()
        {
            room.Heartbeat(session, rig.Alex);
            room.HearThatItListens(rig.Camera, null);
        }

        rig.Pictures.ProbeAsync(rig.Route, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorVerdict.Failing);
        await rig.RunAsync(room, TimeSpan.FromMinutes(3), Listen);
        room.State().Health.Should().Equal(BabyMonitorReasons.NoPicture);

        rig.Pictures.ProbeAsync(rig.Route, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(BabyMonitorVerdict.Ok);
        rig.Cameras.ReadAsync(rig.Camera, Arg.Any<CancellationToken>()).Returns(BabyMonitorCameraReading.Gone);
        await rig.RunAsync(room, TimeSpan.FromMinutes(3), Listen);
        room.State().Health.Should().Contain(BabyMonitorReasons.CameraOffline);

        rig.Cameras.ReadAsync(rig.Camera, Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraReading(true, false, rig.Route));
        await rig.RunAsync(room, TimeSpan.FromMinutes(3), Listen);
        room.State().Health.Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_that_cannot_be_read_keeps_its_last_reading()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;
        await rig.RunAsync(room, TimeSpan.FromSeconds(10));
        rig.Cameras.ReadAsync(rig.Camera, Arg.Any<CancellationToken>()).Returns<Task<BabyMonitorCameraReading>>(_ => throw new TimeoutException());

        await rig.RunAsync(room, TimeSpan.FromMinutes(3), () => room.Heartbeat(session, rig.Alex));

        room.State().Health.Should().NotContain(BabyMonitorReasons.CameraOffline);
    }

    [Fact]
    public async Task A_deleted_profile_ends_the_alarm_renews_no_session_and_removes_what_was_stored()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;
        room.Hear(rig.Camera, "crying", 0.9);
        await room.Settled;
        rig.Saved.Should().NotBeNull();

        rig.Profile = null;
        var goesOn = await rig.RunAsync(room, BabyMonitorRoomRig.Second);

        goesOn.Should().BeFalse();
        room.HasProfile.Should().BeFalse();
        room.Heartbeat(session, rig.Alex).Should().BeNull();
        room.StartSession(rig.Alex, "phone").Outcome.Should().Be(BabyMonitorSessionStartOutcome.NoProfile);
        rig.Sent[^1].Message.Should().Match<BabyMonitorMessage>(message =>
            message.Kind == BabyMonitorMessageKinds.Ended && message.Reason == BabyMonitorReasons.ProfileChanged);
        rig.Saved.Should().BeNull();
    }

    [Fact]
    public async Task A_changed_profile_is_used_from_the_next_tick_on()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");
        await rig.RunAsync(room, BabyMonitorRoomRig.Second);
        rig.Profile = rig.Profile! with
        {
            Members = new Dictionary<Guid, string> { [rig.Sam] = "Sam" },
            Rules = rig.Profile.Rules with { ProfileVersion = 2 },
        };

        await rig.RunAsync(room, BabyMonitorRoomRig.Second);
        room.Hear(rig.Camera, "crying", 0.9);

        rig.KindsFor(rig.Alex).Should().BeEmpty();
        rig.KindsFor(rig.Sam).Should().Equal(BabyMonitorMessageKinds.Alert);
    }

    [Fact]
    public async Task A_sound_and_a_sign_of_listening_are_judged_by_the_profile_as_it_is_now()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");
        var otherCamera = Guid.NewGuid();
        var barking = rig.Profile!.Rules with { CameraDeviceId = otherCamera, SoundClasses = new HashSet<string> { "barking" } };
        rig.Profile = rig.Profile with { CameraDeviceId = otherCamera, Rules = barking };

        room.HearThatItListens(rig.Camera, "barking");
        rig.KindsFor(rig.Alex).Should().BeEmpty();
        room.HearThatItListens(otherCamera, "barking");
        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
    }

    [Fact]
    public async Task A_new_sound_class_of_a_running_room_rings_with_the_very_next_sound()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");
        rig.Profile = rig.Profile! with { Rules = rig.Profile.Rules with { SoundClasses = new HashSet<string> { "barking" } } };

        room.Hear(rig.Camera, "barking", 0.9);

        rig.KindsFor(rig.Alex).Should().Equal(BabyMonitorMessageKinds.Alert);
    }

    [Fact]
    public async Task A_session_started_in_a_quiet_room_uses_the_profile_as_it_is_now()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        (await rig.RunAsync(room, TimeSpan.FromSeconds(rig.Options.SessionTtlSeconds + 1))).Should().BeFalse();
        rig.Profile = rig.Profile! with { Members = new Dictionary<Guid, string> { [rig.Sam] = "Samantha" } };

        room.StartSession(rig.Sam, "phone").State!.MemberNames.Should().Equal(new Dictionary<Guid, string> { [rig.Sam] = "Samantha" });

        rig.Profile = null;
        room.StartSession(rig.Sam, "phone").Outcome.Should().Be(BabyMonitorSessionStartOutcome.NoProfile);
    }

    [Fact]
    public async Task A_session_lives_as_long_as_it_is_renewed_by_its_own_user()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;

        await rig.RunAsync(room, TimeSpan.FromSeconds(3 * rig.Options.SessionTtlSeconds), () => room.Heartbeat(session, rig.Alex));
        room.LiveSessions().Should().ContainSingle().Which.SessionId.Should().Be(session);
        room.Heartbeat(session, rig.Sam).Should().BeNull();
        room.EndSession(session, rig.Sam).Should().Be(BabyMonitorSessionEnd.NotYours);

        await rig.RunAsync(room, TimeSpan.FromSeconds(rig.Options.SessionTtlSeconds + 1));
        room.LiveSessions().Should().BeEmpty();
        room.Heartbeat(session, rig.Alex).Should().BeNull();
        room.EndSession(session, rig.Alex).Should().Be(BabyMonitorSessionEnd.Missing);
    }

    [Fact]
    public async Task One_phone_holds_one_session_and_the_number_of_sessions_is_limited()
    {
        var rig = new BabyMonitorRoomRig();
        rig.Options.MaxSessionsPerProfile = 2;
        var room = await rig.OpenAsync();

        room.StartSession(rig.Alex, "phone");
        var again = room.StartSession(rig.Alex, "phone").SessionId;
        room.LiveSessions().Should().ContainSingle().Which.SessionId.Should().Be(again);

        room.StartSession(rig.Sam, "phone").Outcome.Should().Be(BabyMonitorSessionStartOutcome.Started);
        room.StartSession(rig.Sam, "tablet").Outcome.Should().Be(BabyMonitorSessionStartOutcome.LimitReached);
    }

    [Fact]
    public async Task A_test_alert_reaches_only_the_user_of_its_session_and_not_twice_in_a_row()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        var session = room.StartSession(rig.Alex, "phone").SessionId;

        room.TestAlert(session, rig.Sam).Should().Be(BabyMonitorTestAlert.SessionUnknown);
        room.TestAlert(session, rig.Alex).Should().Be(BabyMonitorTestAlert.Sent);
        room.TestAlert(session, rig.Alex).Should().Be(BabyMonitorTestAlert.TooSoon);
        await rig.RunAsync(room, TimeSpan.FromSeconds(rig.Options.TestAlertCooldownSeconds), () => room.Heartbeat(session, rig.Alex));
        room.TestAlert(session, rig.Alex).Should().Be(BabyMonitorTestAlert.Sent);

        rig.Sent.Should().HaveCount(2).And.OnlyContain(item =>
            item.UserId == rig.Alex && item.Message.Kind == BabyMonitorMessageKinds.Test && item.Message.SessionId == session);
    }

    [Fact]
    public async Task An_episode_that_is_not_the_open_one_cannot_be_acknowledged()
    {
        var rig = new BabyMonitorRoomRig();
        var room = await rig.OpenAsync();
        room.StartSession(rig.Alex, "phone");
        room.Acknowledge(Guid.NewGuid(), rig.Alex).Should().BeFalse();

        room.Hear(rig.Camera, "crying", 0.9);
        room.Acknowledge(Guid.NewGuid(), rig.Alex).Should().BeFalse();
        room.Acknowledge(room.State().Episode!.Id, rig.Alex).Should().BeTrue();
        room.Acknowledge(room.State().Episode!.Id, rig.Sam).Should().BeTrue();
        await room.Settled;

        rig.KindsFor(rig.Sam).Should().Equal(BabyMonitorMessageKinds.Alert, BabyMonitorMessageKinds.Acknowledged);
        room.State().Episode!.AcknowledgedBy.Should().Be(rig.Alex);
    }
}
