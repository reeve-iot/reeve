namespace Reeve.Application.BabyMonitor.Evaluation;

using Reeve.Contracts;

public abstract record BabyMonitorInput(DateTimeOffset At);

public sealed record BabyMonitorSoundInput(DateTimeOffset At, Guid CameraDeviceId, string? SoundClass, double? Confidence)
    : BabyMonitorInput(At);

public sealed record BabyMonitorMotionInput(DateTimeOffset At, bool CameraAvailable, bool? Motion) : BabyMonitorInput(At);

public sealed record BabyMonitorAcknowledgeInput(DateTimeOffset At, Guid EpisodeId, Guid UserId) : BabyMonitorInput(At);

public sealed record BabyMonitorTickInput(DateTimeOffset At) : BabyMonitorInput(At);

public enum BabyMonitorEffectKind
{
    Alert,
    Reminder,
    Acknowledged,
    Ended,
    MotionStuck,
}

public sealed record BabyMonitorEffect(BabyMonitorEffectKind Kind, BabyMonitorEpisode? Episode, string? Reason = null, Guid? UserId = null);

public sealed record BabyMonitorStep(BabyMonitorMachineState State, IReadOnlyList<BabyMonitorEffect> Effects);

public static class BabyMonitorEpisodeMachine
{
    public static BabyMonitorStep Run(
        BabyMonitorMachineState? state,
        BabyMonitorRules rules,
        IReadOnlyList<BabyMonitorInput> inputs,
        DateTimeOffset now,
        Guid newEpisodeId)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(inputs);
        var effects = new List<BabyMonitorEffect>();
        var current = Collect(Reconfigure(state ?? BabyMonitorMachineState.Initial(rules), rules), effects);
        foreach (var input in inputs)
        {
            current = Collect(Apply(current, rules, input, now, newEpisodeId), effects);
        }

        current = Collect(Apply(current, rules, new BabyMonitorTickInput(now), now, newEpisodeId), effects);
        return new BabyMonitorStep(current, effects);
    }

    public static BabyMonitorStep Reconfigure(BabyMonitorMachineState state, BabyMonitorRules rules)
    {
        if (state.ProfileVersion == rules.ProfileVersion && state.CameraDeviceId == rules.CameraDeviceId)
        {
            return Unchanged(state);
        }

        var effects = new List<BabyMonitorEffect>();
        var episode = state.Episode;
        if (episode is not null && state.CameraDeviceId != rules.CameraDeviceId)
        {
            effects.Add(new BabyMonitorEffect(BabyMonitorEffectKind.Ended, episode, BabyMonitorReasons.ProfileChanged));
            episode = null;
        }

        var next = state with
        {
            ProfileVersion = rules.ProfileVersion,
            CameraDeviceId = rules.CameraDeviceId,
            RecentDetections = [],
            MotionTrueSince = null,
            LastMotionSampleAt = null,
            MotionStuck = false,
            Episode = episode,
        };
        return new BabyMonitorStep(next, effects);
    }

    public static BabyMonitorStep Apply(
        BabyMonitorMachineState state,
        BabyMonitorRules rules,
        BabyMonitorInput input,
        DateTimeOffset now,
        Guid newEpisodeId)
        => input switch
        {
            BabyMonitorSoundInput sound => ApplySound(state, rules, sound, now, newEpisodeId),
            BabyMonitorMotionInput motion => ApplyMotion(state, rules, motion, now, newEpisodeId),
            BabyMonitorAcknowledgeInput acknowledge => ApplyAcknowledge(state, acknowledge),
            BabyMonitorTickInput => ApplyTick(state, rules, now),
            _ => Unchanged(state),
        };

    private static BabyMonitorStep ApplySound(
        BabyMonitorMachineState state, BabyMonitorRules rules, BabyMonitorSoundInput sound, DateTimeOffset now, Guid newEpisodeId)
    {
        if (rules.SoundClasses.Count == 0
            || sound.CameraDeviceId != rules.CameraDeviceId
            || sound.SoundClass is not { } soundClass
            || !rules.SoundClasses.Contains(soundClass)
            || (sound.Confidence is { } confidence && confidence < rules.SoundMinConfidence)
            || now - sound.At > BabyMonitorTimings.StaleInputAge)
        {
            return Unchanged(state);
        }

        if (state.Episode is { } episode)
        {
            return Unchanged(state with { Episode = episode with { LastActivityAt = Max(episode.LastActivityAt, sound.At) } });
        }

        var recent = state.RecentDetections.Where(at => at >= sound.At - rules.SoundWindow).Append(sound.At).ToList();
        return recent.Count >= rules.SoundCount
            ? StartEpisode(state, BabyMonitorTrigger.Sound, soundClass, sound.At, now, newEpisodeId)
            : Unchanged(state with { RecentDetections = recent });
    }

    private static BabyMonitorStep ApplyMotion(
        BabyMonitorMachineState state, BabyMonitorRules rules, BabyMonitorMotionInput motion, DateTimeOffset now, Guid newEpisodeId)
    {
        if (!rules.MotionEnabled)
        {
            return Unchanged(state with { MotionTrueSince = null, LastMotionSampleAt = null, MotionStuck = false });
        }

        if (motion.Motion is null)
        {
            return Unchanged(state with { MotionTrueSince = null, LastMotionSampleAt = motion.At });
        }

        if (motion.Motion == false)
        {
            return Unchanged(state with { MotionTrueSince = null, LastMotionSampleAt = motion.At, MotionStuck = false });
        }

        var continuous = state.MotionTrueSince is not null
            && state.LastMotionSampleAt is { } last
            && motion.At - last <= BabyMonitorTimings.MotionSampleGap;
        var since = continuous ? state.MotionTrueSince!.Value : motion.At;
        var next = state with { MotionTrueSince = since, LastMotionSampleAt = motion.At };

        if (next.MotionStuck)
        {
            return Unchanged(next);
        }

        var effects = new List<BabyMonitorEffect>();
        var held = motion.At - since;
        if (next.Episode is { } episode)
        {
            next = next with { Episode = episode with { LastActivityAt = Max(episode.LastActivityAt, motion.At) } };
        }
        else if (held >= rules.MotionMinDuration)
        {
            var started = StartEpisode(next, BabyMonitorTrigger.Motion, null, motion.At, now, newEpisodeId);
            next = started.State;
            effects.AddRange(started.Effects);
        }

        if (held >= BabyMonitorTimings.MotionStuckAfter)
        {
            next = next with { MotionStuck = true };
            effects.Add(new BabyMonitorEffect(BabyMonitorEffectKind.MotionStuck, next.Episode, BabyMonitorReasons.MotionStuck));
        }

        return new BabyMonitorStep(next, effects);
    }

    private static BabyMonitorStep ApplyAcknowledge(BabyMonitorMachineState state, BabyMonitorAcknowledgeInput acknowledge)
    {
        if (state.Episode is not { } episode || episode.Id != acknowledge.EpisodeId || episode.IsAcknowledged)
        {
            return Unchanged(state);
        }

        var acknowledged = episode with { AcknowledgedBy = acknowledge.UserId, AcknowledgedAt = acknowledge.At };
        return new BabyMonitorStep(
            state with { Episode = acknowledged },
            [new BabyMonitorEffect(BabyMonitorEffectKind.Acknowledged, acknowledged, UserId: acknowledge.UserId)]);
    }

    private static BabyMonitorStep ApplyTick(BabyMonitorMachineState state, BabyMonitorRules rules, DateTimeOffset now)
    {
        if (state.Episode is not { } episode)
        {
            return Unchanged(state);
        }

        if (now - episode.LastActivityAt >= rules.QuietPeriod)
        {
            return new BabyMonitorStep(
                state with { Episode = null, RecentDetections = [] },
                [new BabyMonitorEffect(BabyMonitorEffectKind.Ended, episode, BabyMonitorReasons.Quiet)]);
        }

        if (!episode.IsAcknowledged)
        {
            return now - episode.LastRingAt >= BabyMonitorTimings.ReRingInterval && episode.LastActivityAt > episode.LastRingAt
                ? Ring(state, episode, BabyMonitorEffectKind.Alert, now)
                : Unchanged(state);
        }

        if (rules.ReminderInterval is not { } interval)
        {
            return Unchanged(state);
        }

        var reminderBase = Max(episode.LastRingAt, episode.AcknowledgedAt!.Value);
        return now - reminderBase >= interval && episode.LastActivityAt > reminderBase
            ? Ring(state, episode, BabyMonitorEffectKind.Reminder, now)
            : Unchanged(state);
    }

    private static BabyMonitorStep StartEpisode(
        BabyMonitorMachineState state, BabyMonitorTrigger trigger, string? soundClass, DateTimeOffset at, DateTimeOffset now, Guid newEpisodeId)
    {
        var episode = new BabyMonitorEpisode(newEpisodeId, at, trigger, soundClass, at, now, 1, null, null);
        return new BabyMonitorStep(
            state with { Episode = episode, RecentDetections = [] },
            [new BabyMonitorEffect(BabyMonitorEffectKind.Alert, episode)]);
    }

    private static BabyMonitorStep Ring(BabyMonitorMachineState state, BabyMonitorEpisode episode, BabyMonitorEffectKind kind, DateTimeOffset now)
    {
        var rung = episode with { LastRingAt = now, RingCount = episode.RingCount + 1 };
        return new BabyMonitorStep(state with { Episode = rung }, [new BabyMonitorEffect(kind, rung)]);
    }

    private static BabyMonitorMachineState Collect(BabyMonitorStep step, List<BabyMonitorEffect> effects)
    {
        effects.AddRange(step.Effects);
        return step.State;
    }

    private static BabyMonitorStep Unchanged(BabyMonitorMachineState state) => new(state, []);

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;
}
