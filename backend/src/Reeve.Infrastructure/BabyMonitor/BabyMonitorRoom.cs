using Microsoft.Extensions.Logging;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;

namespace Reeve.Infrastructure.BabyMonitor;

internal sealed partial class BabyMonitorRoom
{
    public static readonly TimeSpan ListeningProofAge = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CameraReadEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProfileReadEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ObservationGap = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SaveActivityEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SameSoundWithin = TimeSpan.FromSeconds(BabyMonitorSoundLimits.RepeatWindowSeconds);

    private readonly BabyMonitorRooms rooms;
    private readonly BabyMonitorDelivery delivery;
    private readonly BabyMonitorSessions sessions;
    private readonly MotionOutageWarning motionOutage;
    private readonly BabyMonitorBackgroundRead<BabyMonitorProfileSnapshot?> profileRead;
    private readonly Dictionary<string, DateTimeOffset> countedSounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset openedAt;

    private BabyMonitorProfileSnapshot? profile;
    private BabyMonitorMachineState? machine;
    private BabyMonitorHealthState? health;
    private List<BabyMonitorRecentEvent> recent = [];
    private DateTimeOffset? activitySavedAt;
    private DateTimeOffset? evaluatedAt;

    private BabyMonitorBackgroundRead<BabyMonitorCameraReading> cameraRead;
    private BabyMonitorBackgroundRead<IReadOnlySet<Guid>> motionRead;
    private BabyMonitorBackgroundRead<(BabyMonitorCameraRoute Route, BabyMonitorVerdict? Verdict)> pictureRead;
    private BabyMonitorCameraReading? camera;
    private DateTimeOffset pictureWarmupFrom;
    private DateTimeOffset heardAt;

    public BabyMonitorRoom(BabyMonitorProfileSnapshot? profile, BabyMonitorSavedRoom? saved, BabyMonitorRooms rooms, BabyMonitorDelivery delivery)
    {
        this.profile = profile;
        this.rooms = rooms;
        this.delivery = delivery;
        sessions = new BabyMonitorSessions(SessionLifetime, rooms.Options.MaxSessionsPerProfile);
        motionOutage = new MotionOutageWarning(rooms.Logger, "the baby monitor sees no camera motion until it answers.");
        openedAt = Now;
        heardAt = openedAt;
        pictureWarmupFrom = rooms.ProcessStartedAt;
        profileRead = new BabyMonitorBackgroundRead<BabyMonitorProfileSnapshot?>(rooms.Time, ProfileReadEvery);
        ForgetCamera();

        if (profile is null)
        {
            if (saved is not null)
            {
                delivery.Clear();
            }

            return;
        }

        if (saved is not null)
        {
            machine = saved.ToMachine();
            recent = [.. saved.Recent.Select(item => item.ToEvent())];
            activitySavedAt = saved.Episode?.LastActivityAt;
        }

        Evaluate(openedAt, []);
    }

    public bool HasProfile => profile is not null;

    public bool IsEvaluating
    {
        get
        {
            var now = Now;
            return profile is not null && (sessions.AnyLive(now) || machine?.Episode is not null || now - openedAt < SessionLifetime);
        }
    }

    public Task Settled => Task.WhenAll(cameraRead.Settled, motionRead.Settled, pictureRead.Settled, profileRead.Settled, delivery.Settled);

    public Task Delivered => delivery.Settled;

    private DateTimeOffset Now => rooms.Time.GetUtcNow();

    private TimeSpan SessionLifetime => TimeSpan.FromSeconds(rooms.Options.SessionTtlSeconds);

    public bool Tick()
    {
        TakeProfile();
        TakeCamera();
        var now = Now;
        Evaluate(now, TakeMotion(now), TakePicture());
        if (!IsEvaluating)
        {
            return false;
        }

        StartReads(now);
        return true;
    }

    public BabyMonitorSessionStart StartSession(Guid userId, string installationId)
    {
        if (profile is null)
        {
            return new BabyMonitorSessionStart { Outcome = BabyMonitorSessionStartOutcome.NoProfile };
        }

        var now = Now;
        if (!sessions.AnyLive(now))
        {
            heardAt = now;
        }

        if (sessions.Start(userId, installationId, now) is not { } sessionId)
        {
            return new BabyMonitorSessionStart { Outcome = BabyMonitorSessionStartOutcome.LimitReached };
        }

        if (!profile.Members.ContainsKey(userId))
        {
            profileRead.MakeDue();
        }

        Remember(new BabyMonitorRecentEvent(now, BabyMonitorRecentEventKinds.SessionStarted, null, null, userId, null));
        Evaluate(now, []);
        return new BabyMonitorSessionStart { Outcome = BabyMonitorSessionStartOutcome.Started, SessionId = sessionId, State = View(now) };
    }

    public BabyMonitorRoomView? Heartbeat(Guid sessionId, Guid userId)
    {
        var now = Now;
        if (profile is null || !sessions.Renew(sessionId, userId, now))
        {
            return null;
        }

        Evaluate(now, []);
        return View(now);
    }

    public BabyMonitorSessionEnd EndSession(Guid sessionId, Guid userId)
    {
        var now = Now;
        var outcome = sessions.End(sessionId, userId, now);
        Evaluate(now, []);
        return outcome;
    }

    public BabyMonitorSession[] LiveSessions() => sessions.Live(Now);

    public BabyMonitorRoomView State()
    {
        var now = Now;
        Evaluate(now, []);
        return View(now);
    }

    public bool Acknowledge(Guid episodeId, Guid userId)
    {
        var now = Now;
        if (machine?.Episode?.Id != episodeId)
        {
            return false;
        }

        Evaluate(now, [new BabyMonitorAcknowledgeInput(now, episodeId, userId)]);
        return true;
    }

    public BabyMonitorTestAlert TestAlert(Guid sessionId, Guid userId)
    {
        var now = Now;
        var outcome = sessions.Test(sessionId, userId, TimeSpan.FromSeconds(rooms.Options.TestAlertCooldownSeconds), now);
        if (outcome == BabyMonitorTestAlert.Sent && profile is not null)
        {
            delivery.Send([userId], new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Test, now) { SessionId = sessionId });
        }

        return outcome;
    }

    public void Hear(Guid cameraId, string soundClass, double? confidence)
    {
        if (!IsEvaluating || profile is null || !profile.Rules.SoundClasses.Contains(soundClass) || confidence < profile.Rules.SoundMinConfidence)
        {
            return;
        }

        var now = Now;
        if (countedSounds.TryGetValue(soundClass, out var counted) && now - counted < SameSoundWithin)
        {
            return;
        }

        countedSounds[soundClass] = now;
        Evaluate(now, [new BabyMonitorSoundInput(now, cameraId, soundClass, confidence)]);
    }

    public void HearThatItListens(Guid cameraId, string? soundClass)
    {
        if (profile?.CameraDeviceId != cameraId)
        {
            return;
        }

        heardAt = Now;
        if (soundClass is not null)
        {
            Hear(cameraId, soundClass, null);
        }
    }

    public void ReadProfileAgain() => profileRead.MakeDue();

    private void Evaluate(DateTimeOffset now, IReadOnlyList<BabyMonitorInput> inputs, BabyMonitorVerdict? picture = null)
    {
        if (profile is null)
        {
            return;
        }

        var step = BabyMonitorEpisodeMachine.Run(machine, profile.Rules, inputs, now, Guid.NewGuid());
        machine = step.State;
        EvaluateHealth(profile, now, picture);
        evaluatedAt = now;

        var members = profile.Members.Keys.ToArray();
        foreach (var effect in step.Effects)
        {
            if (BabyMonitorRoomMessages.RecentEventOf(effect, now) is { } item)
            {
                Remember(item);
            }

            delivery.Send(members, BabyMonitorRoomMessages.For(profile, effect, now));
        }

        if (step.Effects.Any(effect => effect.Kind != BabyMonitorEffectKind.MotionStuck) || ActivityMovedOn(machine.Episode))
        {
            activitySavedAt = machine.Episode?.LastActivityAt;
            delivery.Save(BabyMonitorSavedRoom.From(machine, recent));
        }
    }

    private bool ActivityMovedOn(BabyMonitorEpisode? episode) =>
        episode is not null && activitySavedAt is { } saved && episode.LastActivityAt - saved >= SaveActivityEvery;

    private void EvaluateHealth(BabyMonitorProfileSnapshot current, DateTimeOffset now, BabyMonitorVerdict? picture)
    {
        BabyMonitorVerdict? availability = camera is null ? null
            : camera.Available && !camera.OperatorStopped ? BabyMonitorVerdict.Ok : BabyMonitorVerdict.Failing;
        BabyMonitorVerdict? listening = current.Rules.SoundClasses.Count == 0 ? null
            : now - heardAt < ListeningProofAge ? BabyMonitorVerdict.Ok : BabyMonitorVerdict.Failing;
        var timings = new BabyMonitorHealthTimings(
            TimeSpan.FromSeconds(rooms.Options.HealthFailingSeconds), ObservationGap,
            TimeSpan.FromSeconds(2.5 * rooms.Options.PictureProbeIntervalSeconds), ObservationGap);
        var step = BabyMonitorHealthMachine.Run(
            health, current.CameraDeviceId, new(sessions.AnyLive(now), availability, picture, listening), timings, now);
        health = step.State;
        foreach (var reason in step.Raised)
        {
            LogHealthRaised(rooms.Logger, reason, current.Id);
        }
    }

    private void StartReads(DateTimeOffset now)
    {
        if (profile is not { } current)
        {
            return;
        }

        profileRead.StartWhenDue(() => rooms.Profiles.LoadAsync(current.Id, CancellationToken.None));
        if (current.CameraDeviceId is not { } cameraId)
        {
            return;
        }

        cameraRead.StartWhenDue(() => rooms.Cameras.ReadAsync(cameraId, CancellationToken.None));
        if (current.Rules.MotionEnabled)
        {
            motionRead.StartWhenDue(() => rooms.Motion.ReadCountedAsync([cameraId], CancellationToken.None));
        }

        if (sessions.AnyLive(now) && camera is { OperatorStopped: false, Route: { } route })
        {
            var warmingUp = now - pictureWarmupFrom < TimeSpan.FromSeconds(rooms.Options.PictureProbeWarmupSeconds);
            pictureRead.StartWhenDue(async () => (route, await rooms.Pictures.ProbeAsync(route, warmingUp, CancellationToken.None)));
        }
    }

    private void TakeProfile()
    {
        if (profileRead.TakeFinished() is not { } read || profile is not { } before)
        {
            return;
        }

        if (!read.IsCompletedSuccessfully)
        {
            rooms.Logger.LogWarning(read.Exception, "Baby monitor profile {ProfileId} could not be read again; the monitor goes on with the last copy.", before.Id);
            return;
        }

        profile = read.Result;
        if (profile is null)
        {
            Close(before);
        }
        else if (profile.CameraDeviceId != before.CameraDeviceId)
        {
            ForgetCamera();
            heardAt = Now;
        }
    }

    private void Close(BabyMonitorProfileSnapshot deleted)
    {
        if (machine?.Episode is { } episode)
        {
            delivery.Send(
                [.. deleted.Members.Keys],
                BabyMonitorRoomMessages.For(deleted, new BabyMonitorEffect(BabyMonitorEffectKind.Ended, episode, BabyMonitorReasons.ProfileChanged), Now));
        }

        machine = null;
        health = null;
        recent = [];
        delivery.Clear();
    }

    private void TakeCamera()
    {
        if (cameraRead.TakeFinished() is not { } read)
        {
            return;
        }

        if (!read.IsCompletedSuccessfully)
        {
            rooms.Logger.LogWarning(read.Exception, "Baby monitor profile {ProfileId}: the camera's state could not be read; the last reading stays.", profile?.Id);
            return;
        }

        if (camera is { OperatorStopped: true } && !read.Result.OperatorStopped)
        {
            pictureWarmupFrom = Now;
        }

        camera = read.Result;
    }

    private BabyMonitorInput[] TakeMotion(DateTimeOffset now)
    {
        if (motionRead.TakeFinished() is not { } read || profile is not { CameraDeviceId: { } cameraId, Rules.MotionEnabled: true })
        {
            return [];
        }

        if (read.IsCompletedSuccessfully)
        {
            motionOutage.Succeeded();
            return [new BabyMonitorMotionInput(now, camera?.Available ?? false, read.Result.Contains(cameraId))];
        }

        motionOutage.Failed(read.Exception ?? (Exception)new TaskCanceledException(read));
        return [new BabyMonitorMotionInput(now, camera?.Available ?? false, null)];
    }

    private BabyMonitorVerdict? TakePicture()
    {
        if (pictureRead.TakeFinished() is not { } read)
        {
            return null;
        }

        if (!read.IsCompletedSuccessfully)
        {
            rooms.Logger.LogWarning(read.Exception, "Baby monitor profile {ProfileId}: the picture check failed; no verdict.", profile?.Id);
            return null;
        }

        return camera is { OperatorStopped: false } && camera.Route == read.Result.Route ? read.Result.Verdict : null;
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(cameraRead), nameof(motionRead), nameof(pictureRead))]
    private void ForgetCamera()
    {
        camera = null;
        cameraRead = new BabyMonitorBackgroundRead<BabyMonitorCameraReading>(rooms.Time, CameraReadEvery);
        motionRead = new BabyMonitorBackgroundRead<IReadOnlySet<Guid>>(rooms.Time, TimeSpan.Zero);
        pictureRead = new BabyMonitorBackgroundRead<(BabyMonitorCameraRoute, BabyMonitorVerdict?)>(
            rooms.Time, TimeSpan.FromSeconds(rooms.Options.PictureProbeIntervalSeconds));
    }

    private void Remember(BabyMonitorRecentEvent item) =>
        recent = [.. recent.Append(item).OrderByDescending(known => known.At).Take(BabyMonitorRoomMessages.MaxRecentEvents)];

    private BabyMonitorRoomView View(DateTimeOffset now)
    {
        var reasons = health?.Reasons() ?? [];
        return new BabyMonitorRoomView
        {
            At = now,
            EvaluatedAt = evaluatedAt,
            Episode = machine?.Episode is { } episode ? BabyMonitorSavedEpisode.From(episode) : null,
            Health = machine?.MotionStuck == true ? [.. reasons, BabyMonitorReasons.MotionStuck] : [.. reasons],
            Recent = [.. recent.Select(BabyMonitorSavedEvent.From)],
            MemberNames = profile?.Members.ToDictionary() ?? [],
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Baby monitor camera health {Reason} raised for profile {ProfileId}.")]
    private static partial void LogHealthRaised(ILogger logger, string reason, Guid profileId);
}
