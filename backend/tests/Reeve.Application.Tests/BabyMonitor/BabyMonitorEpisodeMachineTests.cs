using AwesomeAssertions;
using Reeve.Application.BabyMonitor.Evaluation;

namespace Reeve.Application.Tests.BabyMonitor;

public sealed class BabyMonitorEpisodeMachineTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly Guid Camera = Guid.NewGuid();
    private static BabyMonitorRules Rules(int count = 1, TimeSpan? quiet = null, TimeSpan? reminder = null, bool motion = true, TimeSpan? motionMin = null)
        => new(Guid.NewGuid(), 1, Camera, new HashSet<string>(["crying"], StringComparer.OrdinalIgnoreCase), count,
            TimeSpan.FromSeconds(10), .6, motion, motionMin ?? TimeSpan.FromSeconds(20), quiet ?? TimeSpan.FromMinutes(3), reminder);
    private static BabyMonitorStep Run(BabyMonitorMachineState? state, BabyMonitorRules rules, DateTimeOffset now, params BabyMonitorInput[] inputs)
        => BabyMonitorEpisodeMachine.Run(state, rules, inputs, now, Guid.NewGuid());
    private static BabyMonitorStep Sound(BabyMonitorMachineState? state, BabyMonitorRules rules, DateTimeOffset at, DateTimeOffset? now = null, string? cls = "crying", double? confidence = null, Guid? camera = null)
        => Run(state, rules, now ?? at, new BabyMonitorSoundInput(at, camera ?? Camera, cls, confidence));

    [Fact] public void Sound_count_and_window_boundaries_are_applied()
    {
        var rules = Rules(2);
        Sound(null, rules, T0).State.Episode.Should().BeNull();
        Sound(null, rules, T0.AddSeconds(11)).State.Episode.Should().BeNull();
        Sound(null, rules, T0).State.Episode.Should().BeNull();
        Sound(Sound(null, rules, T0).State, rules, T0.AddSeconds(9)).State.Episode.Should().NotBeNull();
    }
    [Fact] public void Sound_guards_reject_wrong_inputs_and_null_confidence_counts()
    {
        var rules = Rules();
        Sound(null, rules, T0, cls:"other").State.Episode.Should().BeNull();
        Sound(null, rules, T0, confidence:.59).State.Episode.Should().BeNull();
        Sound(null, rules, T0, camera:Guid.NewGuid()).State.Episode.Should().BeNull();
        Sound(null, rules, T0.AddSeconds(-61), T0).State.Episode.Should().BeNull();
        Sound(null, rules, T0, cls:"CRYING", confidence:null).State.Episode.Should().NotBeNull();
        Sound(null, Rules() with { SoundClasses = new HashSet<string>() }, T0).State.Episode.Should().BeNull();
    }
    [Fact] public void Acknowledgement_does_not_end_episode_and_quiet_boundary_does()
    {
        var rules = Rules(quiet:TimeSpan.FromMinutes(3));
        var initial = Sound(null, rules, T0).State;
        var started = initial.Episode!;
        var ack = Run(initial, rules, T0.AddSeconds(1), new BabyMonitorAcknowledgeInput(T0.AddSeconds(1), started.Id, Guid.NewGuid()));
        ack.State.Episode!.IsAcknowledged.Should().BeTrue();
        ack.State.Episode.LastActivityAt.Should().Be(T0);
        Run(ack.State, rules, T0.AddMinutes(3)).Effects.Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.Ended && e.Reason == Reeve.Contracts.BabyMonitorReasons.Quiet);
    }
    [Fact] public void Rering_requires_activity_and_repeats_after_each_interval()
    {
        var rules = Rules(quiet:TimeSpan.FromMinutes(20));
        var open = Sound(null, rules, T0).State;
        var atFive = Run(open, rules, T0.AddMinutes(5), new BabyMonitorSoundInput(T0.AddMinutes(4), Camera, "crying", null));
        atFive.State.Episode!.RingCount.Should().Be(2);
        var atTen = Run(atFive.State, rules, T0.AddMinutes(10), new BabyMonitorSoundInput(T0.AddMinutes(9), Camera, "crying", null));
        atTen.State.Episode!.RingCount.Should().Be(3);
        Run(open, rules, T0.AddMinutes(5)).Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Alert);
    }
    [Fact] public void Reminder_waits_from_ack_and_repeats()
    {
        var rules = Rules(quiet:TimeSpan.FromMinutes(20), reminder:TimeSpan.FromMinutes(3));
        var open = Sound(null, rules, T0).State;
        var id = open.Episode!.Id;
        var ack = Run(open, rules, T0.AddMinutes(1), new BabyMonitorAcknowledgeInput(T0.AddMinutes(1), id, Guid.NewGuid())).State;
        ack.Episode!.IsAcknowledged.Should().BeTrue();
        Run(ack, rules, T0.AddMinutes(3), new BabyMonitorSoundInput(T0.AddMinutes(2), Camera, "crying", null)).Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Reminder);
        var first = Run(ack, rules, T0.AddMinutes(4), new BabyMonitorSoundInput(T0.AddMinutes(3), Camera, "crying", null));
        first.State.Episode!.RingCount.Should().Be(2);
        var second = Run(first.State, rules, T0.AddMinutes(7), new BabyMonitorSoundInput(T0.AddMinutes(6), Camera, "crying", null));
        second.State.Episode!.RingCount.Should().Be(3);
    }
    [Fact] public void Reconfiguration_keeps_episode_for_edit_and_ends_for_camera_change()
    {
        var rules = Rules(); var open = Sound(null, rules, T0).State;
        var edit = BabyMonitorEpisodeMachine.Reconfigure(open, rules with { ProfileVersion = 2 });
        edit.State.Episode.Should().NotBeNull();
        var changed = BabyMonitorEpisodeMachine.Reconfigure(edit.State, rules with { ProfileVersion = 3, CameraDeviceId = Guid.NewGuid() });
        changed.State.Episode.Should().BeNull();
        changed.Effects.Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.Ended && e.Reason == Reeve.Contracts.BabyMonitorReasons.ProfileChanged);
    }
    [Fact] public void Motion_resets_on_false_unavailable_and_gap_and_emits_stuck_once()
    {
        var r = Rules(motionMin:TimeSpan.FromSeconds(5));
        var first = Run(null, r, T0, new BabyMonitorMotionInput(T0, true, true)).State;
        var reset = Run(first, r, T0.AddSeconds(6), new BabyMonitorMotionInput(T0.AddSeconds(6), true, true));
        reset.State.Episode.Should().BeNull();
        var opened = Run(reset.State, r, T0.AddSeconds(11), new BabyMonitorMotionInput(T0.AddSeconds(11), true, true));
        opened.State.Episode.Should().NotBeNull();
        var falseSample = Run(opened.State, r, T0.AddSeconds(12), new BabyMonitorMotionInput(T0.AddSeconds(12), true, false));
        falseSample.State.MotionStuck.Should().BeFalse();
        var disabled = Run(falseSample.State, r with { MotionEnabled = false }, T0.AddSeconds(13), new BabyMonitorMotionInput(T0.AddSeconds(13), true, true));
        disabled.State.MotionTrueSince.Should().BeNull();
    }
    [Fact] public void Motion_stuck_is_emitted_once_then_rearmed_by_false()
    {
        var r = Rules(motionMin:TimeSpan.FromMinutes(11), quiet:TimeSpan.FromMinutes(20));
        BabyMonitorMachineState? state = null; var effects = new List<BabyMonitorEffect>();
        for (var i = 0; i <= 600; i++) { var at = T0.AddSeconds(i); var step = Run(state, r, at, new BabyMonitorMotionInput(at, true, true)); state = step.State; effects.AddRange(step.Effects); }
        effects.Count(e => e.Kind == BabyMonitorEffectKind.MotionStuck).Should().Be(1);
        var held = Run(state, r, T0.AddSeconds(601), new BabyMonitorMotionInput(T0.AddSeconds(601), true, true));
        held.Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.MotionStuck);
        var reset = Run(held.State, r, T0.AddSeconds(602), new BabyMonitorMotionInput(T0.AddSeconds(602), true, false));
        reset.State.MotionStuck.Should().BeFalse();
    }

    [Fact] public void Sound_threshold_window_boundary_and_multiple_detections()
    {
        var r = Rules(2);
        Sound(Sound(null, r, T0).State, r, T0.AddSeconds(10)).State.Episode.Should().NotBeNull();
        Sound(Sound(null, r, T0).State, r, T0.AddSeconds(10).AddTicks(1)).State.Episode.Should().BeNull();
    }
    [Fact] public void Sound_floor_is_inclusive_and_guards_include_null_and_case()
    {
        var r = Rules();
        Sound(null, r, T0, confidence:.6).State.Episode.Should().NotBeNull();
        Sound(null, r, T0, confidence:.599).State.Episode.Should().BeNull();
        Sound(null, r, T0, cls:null).State.Episode.Should().BeNull();
    }
    [Fact] public void Sound_stale_boundary_is_inclusive()
    {
        var r = Rules();
        Sound(null, r, T0, T0.AddSeconds(60)).State.Episode.Should().NotBeNull();
        Sound(null, r, T0, T0.AddSeconds(60).AddTicks(1)).State.Episode.Should().BeNull();
    }
    [Fact] public void Motion_minimum_and_gap_boundaries_are_inclusive()
    {
        var r = Rules(motionMin:TimeSpan.FromSeconds(5));
        var state = Run(null, r, T0, new BabyMonitorMotionInput(T0, true, true)).State;
        Run(state, r, T0.AddSeconds(5), new BabyMonitorMotionInput(T0.AddSeconds(5), true, true)).State.Episode.Should().NotBeNull();
        state = Run(null, r, T0, new BabyMonitorMotionInput(T0, true, true)).State;
        var restarted = Run(state, r, T0.AddSeconds(5).AddTicks(1), new BabyMonitorMotionInput(T0.AddSeconds(5).AddTicks(1), true, true));
        restarted.State.Episode.Should().BeNull();
        restarted.State.MotionTrueSince.Should().Be(T0.AddSeconds(5).AddTicks(1));
    }
    [Fact] public void Counted_motion_on_an_unavailable_camera_starts_an_episode_and_no_motion_does_not()
    {
        var r = Rules(motionMin:TimeSpan.FromSeconds(5));
        var counted = Run(null, r, T0, new BabyMonitorMotionInput(T0, false, true)).State;
        Run(counted, r, T0.AddSeconds(5), new BabyMonitorMotionInput(T0.AddSeconds(5), false, true)).Effects
            .Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.Alert);
        var none = Run(null, r, T0, new BabyMonitorMotionInput(T0, false, false)).State;
        var later = Run(none, r, T0.AddSeconds(5), new BabyMonitorMotionInput(T0.AddSeconds(5), false, false));
        later.State.Episode.Should().BeNull();
        later.Effects.Should().BeEmpty();
    }
    [Fact] public void Disabled_motion_does_not_extend_an_episode()
    {
        var r = Rules(motionMin:TimeSpan.FromSeconds(5));
        var open = Sound(null, r, T0).State;
        var disabled = Run(open, r with { MotionEnabled = false, QuietPeriod = TimeSpan.FromSeconds(5) }, T0.AddSeconds(5), new BabyMonitorMotionInput(T0.AddSeconds(5), true, true));
        disabled.Effects.Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.Ended);
    }
    [Fact] public void Motion_stuck_boundary_and_unknown_motion_does_not_rearm()
    {
        var r = Rules(motionMin:TimeSpan.FromMinutes(11));
        BabyMonitorMachineState? s = null;
        for (var i=0;i<600;i++) { var at=T0.AddSeconds(i); s=Run(s,r,at,new BabyMonitorMotionInput(at,true,true)).State; }
        var before = Run(s,r,T0.AddSeconds(600).AddTicks(-1),new BabyMonitorMotionInput(T0.AddSeconds(600).AddTicks(-1),true,true));
        before.Effects.Should().NotContain(e=>e.Kind==BabyMonitorEffectKind.MotionStuck);
        var edge=Run(before.State,r,T0.AddSeconds(600),new BabyMonitorMotionInput(T0.AddSeconds(600),true,true));
        edge.Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.MotionStuck);
        var unavailable=Run(edge.State,r,T0.AddSeconds(601),new BabyMonitorMotionInput(T0.AddSeconds(601),false,null));
        unavailable.State.MotionStuck.Should().BeTrue();
    }
    [Fact] public void Rering_requires_activity_and_fires_on_boundary_and_third_ring()
    {
        var r=Rules(quiet:TimeSpan.FromMinutes(30)); var opened=Sound(null,r,T0).State;
        var pre=Run(opened,r,T0.AddMinutes(5).AddTicks(-1),new BabyMonitorSoundInput(T0.AddMinutes(4),Camera,"crying",null));
        pre.State.Episode!.RingCount.Should().Be(1);
        var edge=Run(pre.State,r,T0.AddMinutes(5),new BabyMonitorSoundInput(T0.AddMinutes(4).AddSeconds(1),Camera,"crying",null));
        edge.State.Episode!.RingCount.Should().Be(2);
        var third=Run(edge.State,r,T0.AddMinutes(10),new BabyMonitorSoundInput(T0.AddMinutes(9),Camera,"crying",null));
        third.State.Episode!.RingCount.Should().Be(3);
    }
    [Fact] public void Reminder_uses_later_ring_or_ack_and_repeats_on_boundary()
    {
        var r=Rules(quiet:TimeSpan.FromMinutes(30),reminder:TimeSpan.FromMinutes(3));
        var opened=Sound(null,r,T0).State;
        var ring=Run(opened,r,T0.AddMinutes(5),new BabyMonitorSoundInput(T0.AddMinutes(4),Camera,"crying",null)).State;
        var ack=Run(ring,r,T0.AddMinutes(6),new BabyMonitorAcknowledgeInput(T0.AddMinutes(6),ring.Episode!.Id,Guid.NewGuid())).State;
        Run(ack,r,T0.AddMinutes(8).AddTicks(-1),new BabyMonitorSoundInput(T0.AddMinutes(7),Camera,"crying",null)).Effects.Should().NotContain(e=>e.Kind==BabyMonitorEffectKind.Reminder);
        var rem=Run(ack,r,T0.AddMinutes(9),new BabyMonitorSoundInput(T0.AddMinutes(8),Camera,"crying",null));
        rem.Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.Reminder);
        Run(rem.State,r,T0.AddMinutes(12),new BabyMonitorSoundInput(T0.AddMinutes(11),Camera,"crying",null)).Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.Reminder);
        var laterSound = Run(rem.State, r, T0.AddMinutes(10), new BabyMonitorSoundInput(T0.AddMinutes(9).AddSeconds(30), Camera, "crying", null));
        laterSound.Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Reminder);
    }
    [Fact] public void Acknowledged_reminder_requires_activity_after_acknowledgement()
    {
        var rules = Rules(quiet: TimeSpan.FromMinutes(30), reminder: TimeSpan.FromMinutes(3));
        var open = Sound(null, rules, T0).State;
        var ack = Run(open, rules, T0.AddSeconds(1), new BabyMonitorAcknowledgeInput(T0.AddSeconds(1), open.Episode!.Id, Guid.NewGuid())).State;
        var silent = Run(ack, rules, T0.AddMinutes(10));
        silent.Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Reminder);
        silent.State.Episode!.RingCount.Should().Be(1);
    }

    [Fact] public void Quiet_boundary_ends_then_a_new_episode_alarms()
    {
        var r=Rules(quiet:TimeSpan.FromMinutes(3)); var first=Sound(null,r,T0).State;
        Run(first,r,T0.AddMinutes(3).AddTicks(-1)).State.Episode.Should().NotBeNull();
        var end=Run(first,r,T0.AddMinutes(3)); end.Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.Ended);
        var next=Run(end.State,r,T0.AddMinutes(3),new BabyMonitorSoundInput(T0.AddMinutes(3),Camera,"crying",null));
        next.State.Episode!.Id.Should().NotBe(first.Episode!.Id);
    }
    [Fact] public void Acknowledge_wrong_id_and_duplicate_are_ignored()
    {
        var r=Rules(); var s=Sound(null,r,T0).State; var id=s.Episode!.Id;
        Run(s,r,T0.AddSeconds(1),new BabyMonitorAcknowledgeInput(T0.AddSeconds(1),Guid.NewGuid(),Guid.NewGuid())).Effects.Should().BeEmpty();
        var ack=Run(s,r,T0.AddSeconds(1),new BabyMonitorAcknowledgeInput(T0.AddSeconds(1),id,Guid.NewGuid()));
        Run(ack.State,r,T0.AddSeconds(2),new BabyMonitorAcknowledgeInput(T0.AddSeconds(2),id,Guid.NewGuid())).Effects.Should().BeEmpty();
    }
    [Fact] public void Camera_change_to_null_ends_episode_and_calm_edit_resets_detection_count()
    {
        var r=Rules(); var s=Sound(null,r,T0).State;
        BabyMonitorEpisodeMachine.Reconfigure(s,r with { ProfileVersion=2, CameraDeviceId=null }).Effects.Should().ContainSingle(e=>e.Reason==Reeve.Contracts.BabyMonitorReasons.ProfileChanged);
        var countRules=Rules(2); var calm=Sound(null,countRules,T0).State;
        var edit=BabyMonitorEpisodeMachine.Reconfigure(calm,countRules with { ProfileVersion=2 });
        Sound(edit.State,countRules with { ProfileVersion=2 },T0.AddSeconds(1)).State.Episode.Should().BeNull();
    }
    [Fact] public void Initial_state_and_explicit_episode_id_are_observable()
    {
        var r=Rules(); var id=Guid.NewGuid();
        var empty=Run(null,r,T0); empty.Effects.Should().BeEmpty(); empty.State.ProfileVersion.Should().Be(r.ProfileVersion);
        var result=BabyMonitorEpisodeMachine.Run(null,r,[new BabyMonitorSoundInput(T0,Camera,"crying",null)],T0,id);
        result.State.Episode!.Id.Should().Be(id);
    }
    [Fact] public void Inputs_apply_in_order_and_acknowledged_sound_updates_activity_without_alert()
    {
        var r=Rules(); var id=Guid.NewGuid(); var user=Guid.NewGuid();
        var result=BabyMonitorEpisodeMachine.Run(null,r,[new BabyMonitorAcknowledgeInput(T0,id,user),new BabyMonitorSoundInput(T0,Camera,"crying",null),new BabyMonitorAcknowledgeInput(T0.AddSeconds(1),id,user)],T0.AddSeconds(1),id);
        result.State.Episode!.IsAcknowledged.Should().BeTrue(); result.Effects.Count(e=>e.Kind==BabyMonitorEffectKind.Alert).Should().Be(1);
        var update=Run(result.State,r,T0.AddSeconds(2),new BabyMonitorSoundInput(T0.AddSeconds(2),Camera,"crying",null));
        update.State.Episode!.LastActivityAt.Should().Be(T0.AddSeconds(2)); update.Effects.Should().NotContain(e=>e.Kind==BabyMonitorEffectKind.Alert);
    }
    [Fact] public void Reconfigure_same_version_and_camera_preserves_state()
    {
        var r=Rules(); var s=Sound(null,r,T0).State;
        BabyMonitorEpisodeMachine.Reconfigure(s,r).State.Should().Be(s);
    }
    [Fact] public void Reconfigure_same_camera_profile_edit_keeps_episode_and_clears_motion_tracking()
    {
        var r=Rules(); var s=Sound(null,r,T0).State with { MotionTrueSince=T0, LastMotionSampleAt=T0, MotionStuck=true };
        var result=BabyMonitorEpisodeMachine.Reconfigure(s,r with { ProfileVersion=2 });
        result.State.Episode.Should().NotBeNull(); result.State.MotionTrueSince.Should().BeNull(); result.State.MotionStuck.Should().BeFalse();
    }
    [Fact] public void Sound_while_episode_open_updates_activity_without_new_episode()
    {
        var r=Rules(); var s=Sound(null,r,T0).State; var result=Sound(s,r,T0.AddSeconds(2));
        result.State.Episode!.LastActivityAt.Should().Be(T0.AddSeconds(2)); result.Effects.Should().BeEmpty();
    }
    [Fact] public void Motion_below_minimum_does_not_alarm_then_crossing_minimum_does()
    {
        var r=Rules(motionMin:TimeSpan.FromSeconds(5)); var s=Run(null,r,T0,new BabyMonitorMotionInput(T0,true,true)).State;
        Run(s,r,T0.AddSeconds(4),new BabyMonitorMotionInput(T0.AddSeconds(4),true,true)).State.Episode.Should().BeNull();
        Run(s,r,T0.AddSeconds(5),new BabyMonitorMotionInput(T0.AddSeconds(5),true,true)).Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.Alert);
    }
    [Fact] public void Motion_false_clears_true_run()
    {
        var r=Rules(motionMin:TimeSpan.FromSeconds(5)); var s=Run(null,r,T0,new BabyMonitorMotionInput(T0,true,true)).State;
        var reset=Run(s,r,T0.AddSeconds(1),new BabyMonitorMotionInput(T0.AddSeconds(1),true,false));
        reset.State.MotionTrueSince.Should().BeNull(); reset.State.LastMotionSampleAt.Should().Be(T0.AddSeconds(1));
    }
    [Fact] public void Motion_missing_value_clears_run_but_preserves_stuck_flag()
    {
        var r=Rules(); var s=Run(null,r,T0,new BabyMonitorMotionInput(T0,true,true)).State with { MotionStuck=true };
        var result=Run(s,r,T0.AddSeconds(1),new BabyMonitorMotionInput(T0.AddSeconds(1),true,null));
        result.State.MotionTrueSince.Should().BeNull(); result.State.MotionStuck.Should().BeTrue();
    }
    [Fact] public void Acknowledgement_records_user_and_emits_once()
    {
        var r=Rules(); var s=Sound(null,r,T0).State; var user=Guid.NewGuid();
        var result=Run(s,r,T0.AddSeconds(1),new BabyMonitorAcknowledgeInput(T0.AddSeconds(1),s.Episode!.Id,user));
        result.State.Episode!.AcknowledgedBy.Should().Be(user); result.Effects.Should().ContainSingle(e=>e.Kind==BabyMonitorEffectKind.Acknowledged && e.UserId==user);
    }
    [Fact] public void Reminder_off_never_emits_and_quietly_acknowledged_episode_remains_open()
    {
        var r=Rules(quiet:TimeSpan.FromMinutes(20)); var s=Sound(null,r,T0).State;
        var ack=Run(s,r,T0.AddSeconds(1),new BabyMonitorAcknowledgeInput(T0.AddSeconds(1),s.Episode!.Id,Guid.NewGuid())).State;
        var result=Run(ack,r,T0.AddMinutes(10),new BabyMonitorSoundInput(T0.AddMinutes(9),Camera,"crying",null));
        result.State.Episode.Should().NotBeNull(); result.Effects.Should().NotContain(e=>e.Kind==BabyMonitorEffectKind.Reminder);
    }
    [Fact] public void Re_ring_activity_must_be_after_last_ring()
    {
        var r=Rules(quiet:TimeSpan.FromMinutes(20)); var s=Sound(null,r,T0).State;
        Run(s,r,T0.AddMinutes(5)).State.Episode!.RingCount.Should().Be(1);
    }
    [Fact] public void Camera_change_in_calm_resets_recent_sound_count()
    {
        var r=Rules(2); var s=Sound(null,r,T0).State;
        var changed=BabyMonitorEpisodeMachine.Reconfigure(s,r with { ProfileVersion=2, CameraDeviceId=Guid.NewGuid() }).State;
        changed.RecentDetections.Should().BeEmpty();
    }
    [Fact] public void Tick_and_acknowledgement_in_calm_have_no_effect()
    {
        var r=Rules(); var result=Run(null,r,T0,new BabyMonitorTickInput(T0),new BabyMonitorAcknowledgeInput(T0,Guid.NewGuid(),Guid.NewGuid()));
        result.Effects.Should().BeEmpty(); result.State.Episode.Should().BeNull();
    }

    [Fact] public void Motion_episode_has_motion_trigger()
    {
        var r = Rules(motionMin: TimeSpan.Zero);
        var step = Run(null, r, T0, new BabyMonitorMotionInput(T0, true, true));
        step.State.Episode!.Trigger.Should().Be(BabyMonitorTrigger.Motion);
    }

    [Fact] public void Motion_stuck_stops_extending_an_episode_and_rearms_after_motion_clears()
    {
        var r = Rules(motionMin: TimeSpan.Zero, quiet: TimeSpan.FromSeconds(3));
        BabyMonitorMachineState? state = null;
        for (var i = 0; i <= 600; i++) state = Run(state, r, T0.AddSeconds(i), new BabyMonitorMotionInput(T0.AddSeconds(i), true, true)).State;
        var ended = Run(state, r, T0.AddSeconds(604), new BabyMonitorMotionInput(T0.AddSeconds(604), true, true));
        ended.State.Episode.Should().BeNull();
        var reset = Run(ended.State, r, T0.AddSeconds(605), new BabyMonitorMotionInput(T0.AddSeconds(605), true, false));
        state = reset.State;
        for (var i = 606; i <= 1205; i++) state = Run(state, r, T0.AddSeconds(i), new BabyMonitorMotionInput(T0.AddSeconds(i), true, true)).State;
        Run(state, r, T0.AddSeconds(1206), new BabyMonitorMotionInput(T0.AddSeconds(1206), true, true)).Effects
            .Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.MotionStuck);
    }

    [Fact] public void Acknowledged_episode_ends_when_camera_changes_and_handover_keeps_deadlines()
    {
        var rules = Rules(quiet: TimeSpan.FromMinutes(10));
        var opened = Sound(null, rules, T0).State;
        var ack = Run(opened, rules, T0.AddSeconds(1), new BabyMonitorAcknowledgeInput(T0.AddSeconds(1), opened.Episode!.Id, Guid.NewGuid())).State;
        var changed = BabyMonitorEpisodeMachine.Reconfigure(ack, rules with { ProfileVersion = 2, CameraDeviceId = Guid.NewGuid() });
        changed.State.Episode.Should().BeNull();
        changed.Effects.Should().ContainSingle(e => e.Kind == BabyMonitorEffectKind.Ended);

        var handedOver = Run(opened, rules, T0.AddMinutes(2));
        handedOver.State.Episode!.StartedAt.Should().Be(opened.Episode!.StartedAt);
        handedOver.State.Episode.LastRingAt.Should().Be(opened.Episode.LastRingAt);
    }

    [Fact] public void Six_hundred_second_minimum_alerts_before_motion_stuck()
    {
        var rules = Rules(motionMin: TimeSpan.FromSeconds(600));
        BabyMonitorMachineState? state = null;
        BabyMonitorStep? last = null;
        for (var i = 0; i <= 600; i++)
        {
            last = Run(state, rules, T0.AddSeconds(i), new BabyMonitorMotionInput(T0.AddSeconds(i), true, true));
            state = last.State;
        }
        last!.Effects.Select(e => e.Kind).Should().ContainInOrder(BabyMonitorEffectKind.Alert, BabyMonitorEffectKind.MotionStuck);
    }

    [Fact] public void Ring_or_reminder_does_not_repeat_inside_its_interval()
    {
        var rules = Rules(quiet: TimeSpan.FromMinutes(30), reminder: TimeSpan.FromMinutes(3));
        var opened = Sound(null, rules, T0).State;
        var ring = Run(opened, rules, T0.AddMinutes(5), new BabyMonitorSoundInput(T0.AddMinutes(4), Camera, "crying", null)).State;
        Run(ring, rules, T0.AddMinutes(9).AddTicks(-1), new BabyMonitorSoundInput(T0.AddMinutes(8), Camera, "crying", null))
            .Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Alert || e.Kind == BabyMonitorEffectKind.Reminder);
        var ack = Run(ring, rules, T0.AddMinutes(6), new BabyMonitorAcknowledgeInput(T0.AddMinutes(6), ring.Episode!.Id, Guid.NewGuid())).State;
        Run(ack, rules, T0.AddMinutes(8).AddTicks(-1), new BabyMonitorSoundInput(T0.AddMinutes(7), Camera, "crying", null))
            .Effects.Should().NotContain(e => e.Kind == BabyMonitorEffectKind.Reminder);
    }

    [Fact] public void Sound_at_the_stale_age_boundary_can_start_and_end_in_the_same_run()
    {
        var rules = Rules(quiet: TimeSpan.FromMinutes(1));
        var result = Run(null, rules, T0, new BabyMonitorSoundInput(T0.AddMinutes(-1), Camera, "crying", .8));
        result.State.Episode.Should().BeNull();
        result.Effects.Select(effect => effect.Kind).Should().ContainInOrder(BabyMonitorEffectKind.Alert, BabyMonitorEffectKind.Ended);
    }
}
