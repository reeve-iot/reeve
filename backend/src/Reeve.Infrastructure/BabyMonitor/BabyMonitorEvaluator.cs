using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed partial class BabyMonitorEvaluator(IBabyMonitorClock clock, IBabyMonitorProfileSource profiles, IBabyMonitorSessionStore sessions,
    IBabyMonitorStateStore states, IBabyMonitorStream stream, IBabyMonitorMotionReader motion, IBabyMonitorDispatcher dispatcher,
    IOptions<BabyMonitorOptions> options, ILogger<BabyMonitorEvaluator> logger, TimeProvider time, BabyMonitorPictureBoard board)
{
    private sealed record Snapshot(BabyMonitorHousehold Household, DateTimeOffset LoadedAt);
    private volatile Snapshot? _household;
    private readonly Dictionary<Guid, int> _lostCommits = [];
    private readonly HashSet<Guid> _newerProfileWarnings = [];
    private readonly Dictionary<Guid, BabyMonitorCameraRoute?> _routes = [];
    private readonly HashSet<Guid> _stoppedCameras = [];
    private DateTimeOffset? _motionBlockedUntil;
    private const int MaxEntriesPerTick = 500;
    private static readonly TimeSpan StateTtlMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AvailabilityGap = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DeliveryBudget = TimeSpan.FromSeconds(5);

    internal void ResetRun()
    {
        _routes.Clear(); _stoppedCameras.Clear(); _motionBlockedUntil = null;
    }

    internal async Task RunTickAsync(CancellationToken ct)
    {
        var now = await clock.NowAsync(ct);
        var snapshot = await RefreshHouseholdAsync(now, ct);
        if (snapshot is null) return;
        var household = snapshot.Household;
        if (!household.Enabled)
        {
            board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?>(), []);
            return;
        }
        var active = await PrepareActiveAsync(household, ct);
        IReadOnlyDictionary<Guid, BabyMonitorMotionReading> readings;
        try { readings = _motionBlockedUntil is { } blocked && now < blocked ? new Dictionary<Guid, BabyMonitorMotionReading>() : await motion.ReadAsync(active.Where(x => x.Profile.CameraDeviceId.HasValue && (x.Profile.Rules.MotionEnabled || x.Sessions.Live.Count > 0)).Select(x => x.Profile.CameraDeviceId!.Value).Distinct().ToArray(), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "Baby monitor motion read failed."); readings = new Dictionary<Guid, BabyMonitorMotionReading>(); }
        var verdicts = SetPictureTargets(active.Where(x => x.Sessions.Live.Count > 0).Select(x => x.Profile.CameraDeviceId), readings);
        foreach (var item in active) try { await EvaluateProfileAsync(item.Profile, item.Sessions, item.Read, readings, now, verdicts, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "Baby monitor evaluation failed for {ProfileId}.", item.Profile.Id); }
        await states.MarkAliveAsync(now, ct);
    }

    private async Task<Snapshot?> RefreshHouseholdAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_household is null || now - _household.LoadedAt >= TimeSpan.FromSeconds(options.Value.ProfileRefreshSeconds))
        {
            try
            {
                var loaded = await profiles.LoadAsync(ct); _household = new Snapshot(loaded, now);
                var present = loaded.Profiles.Select(p => p.Id).ToHashSet();
                foreach (var gone in _lostCommits.Keys.Where(id => !present.Contains(id)).ToArray()) _lostCommits.Remove(gone);
                _newerProfileWarnings.IntersectWith(present);
                var cameras = loaded.Profiles.Select(p => p.CameraDeviceId).OfType<Guid>().ToHashSet();
                foreach (var gone in _routes.Keys.Where(id => !cameras.Contains(id)).ToArray()) _routes.Remove(gone);
                _stoppedCameras.IntersectWith(cameras);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Baby monitor profile refresh failed.");
                if (_household is null) return null;
                _household = _household with { LoadedAt = now + TimeSpan.FromSeconds(Math.Max(options.Value.ProfileRefreshSeconds, 30)) };
                _motionBlockedUntil = now + TimeSpan.FromSeconds(Math.Max(options.Value.ProfileRefreshSeconds, 30));
            }
        }
        return _household;
    }

    private async Task<List<(BabyMonitorProfileSnapshot Profile, BabyMonitorSessionList Sessions, BabyMonitorStateRead Read)>> PrepareActiveAsync(BabyMonitorHousehold household, CancellationToken ct)
    {
        var active = new List<(BabyMonitorProfileSnapshot Profile, BabyMonitorSessionList Sessions, BabyMonitorStateRead Read)>();
        foreach (var profile in household.Profiles)
        {
            try
            {
                var list = await sessions.ListAsync(profile.Id, ct); var read = await states.ReadAsync(profile.Id, ct);
                if (list.Live.Count == 0 && list.Lapsed.Count == 0 && read.State?.Machine.Episode is null) { await states.TryDeleteIdleAsync(profile.Id, read.Raw, ct); continue; }
                active.Add((profile, list, read));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning(ex, "Baby monitor profile preparation failed for {ProfileId}.", profile.Id); }
        }
        return active;
    }

    private IReadOnlyDictionary<Guid, BabyMonitorVerdict> SetPictureTargets(IEnumerable<Guid?> liveCameras, IReadOnlyDictionary<Guid, BabyMonitorMotionReading> readings)
    {
        var reEnabled = new List<Guid>();
        foreach (var (camera, reading) in readings)
        {
            if (reading.OperatorStopped) { _stoppedCameras.Add(camera); _routes.Remove(camera); }
            else
            {
                if (_stoppedCameras.Remove(camera)) reEnabled.Add(camera);
                _routes[camera] = reading.Route;
            }
        }
        var targets = new Dictionary<Guid, BabyMonitorCameraRoute?>();
        foreach (var camera in liveCameras.OfType<Guid>().Distinct())
        {
            if (readings.TryGetValue(camera, out var reading) ? reading.OperatorStopped : _stoppedCameras.Contains(camera)) continue;
            targets[camera] = _routes.GetValueOrDefault(camera);
        }
        board.SetTargets(targets, reEnabled);
        return board.TakeNew();
    }

    internal async Task EvaluateProfileAsync(BabyMonitorProfileSnapshot profile, BabyMonitorSessionList sessionList, BabyMonitorStateRead read,
        IReadOnlyDictionary<Guid, BabyMonitorMotionReading> motionByCamera, DateTimeOffset now, IReadOnlyDictionary<Guid, BabyMonitorVerdict> pictureVerdicts,
        CancellationToken ct)
    {
        var stored = read.State;
        if (ShouldSkipForNewerStoredProfile(profile, stored, now)) return;
        var entries = await stream.ReadAfterAsync(profile.Id, stored?.Cursor ?? BabyMonitorStoredState.StreamOrigin, MaxEntriesPerTick, ct);
        var inputs = CollectInputs(profile, entries, motionByCamera, now, out var commands);
        var step = BabyMonitorEpisodeMachine.Run(stored?.Machine, profile.Rules, inputs, now, Guid.NewGuid());
        var healthStep = RunHealth(profile, stored, sessionList, motionByCamera, pictureVerdicts, now);
        var next = new BabyMonitorStoredState(BabyMonitorStoredState.CurrentSchemaVersion, step.State,
            entries.Count > 0 ? entries[^1].Id : stored?.Cursor ?? BabyMonitorStoredState.StreamOrigin,
            RecentEvents(stored?.Recent ?? [], step.Effects, commands, now), Guid.NewGuid()) { LastCommittedAtUtc = now, Health = healthStep.State };
        var outcome = await states.TryCommitAsync(profile.Id, read.Raw, next, profile.Rules.QuietPeriod + StateTtlMargin,
            sessionList.Lapsed.Select(s => s.SessionId).ToArray(), ct);
        if (outcome != BabyMonitorCommitOutcome.Committed)
        {
            var misses = _lostCommits.GetValueOrDefault(profile.Id) + 1;
            _lostCommits[profile.Id] = misses;
            if (misses == 5) logger.LogWarning("Baby monitor profile {ProfileId} lost five consecutive state commits.", profile.Id);
            return;
        }
        _lostCommits.Remove(profile.Id);
        foreach (var reason in healthStep.Raised) LogCameraHealthRaised(logger, reason, profile.Id);
        var outgoing = new List<BabyMonitorOutgoing>();
        foreach (var effect in step.Effects)
            outgoing.Add(new(BuildEffectMessage(profile, effect, now), BabyMonitorAudience.AllLive));
        AddTestMessages(outgoing, profile, commands, now);
        if (outgoing.Count == 0) return;
        using var deliveryTimeout = new CancellationTokenSource(DeliveryBudget, time);
        try { await dispatcher.DispatchAsync(profile, sessionList, outgoing, deliveryTimeout.Token); }
        catch (Exception ex) { logger.LogWarning(ex, "Baby monitor committed {Count} message(s) for profile {ProfileId} but dispatch failed; phones reconcile from State.", outgoing.Count, profile.Id); }
    }

    private bool ShouldSkipForNewerStoredProfile(BabyMonitorProfileSnapshot profile, BabyMonitorStoredState? stored, DateTimeOffset now)
    {
        if (stored is not null && profile.Rules.ProfileVersion < stored.Machine.ProfileVersion)
        {
            if (_newerProfileWarnings.Add(profile.Id)) logger.LogWarning("Stored baby monitor profile {ProfileId} has newer version {StoredVersion} than database version {DatabaseVersion}.", profile.Id, stored.Machine.ProfileVersion, profile.Rules.ProfileVersion);
            if (stored.LastCommittedAtUtc is { } committed && now - committed < TimeSpan.FromSeconds(2 * options.Value.ProfileRefreshSeconds)) return true;
        }
        else _newerProfileWarnings.Remove(profile.Id);
        return false;
    }

    private static List<BabyMonitorInput> CollectInputs(BabyMonitorProfileSnapshot profile, IReadOnlyList<BabyMonitorStreamEntry> entries,
        IReadOnlyDictionary<Guid, BabyMonitorMotionReading> motionByCamera, DateTimeOffset now, out List<BabyMonitorStreamEntry> commands)
    {
        var inputs = new List<BabyMonitorInput>(); commands = new List<BabyMonitorStreamEntry>();
        foreach (var entry in entries) switch (entry)
        {
            case BabyMonitorSoundEntry sound: inputs.Add(new BabyMonitorSoundInput(sound.At, sound.CameraDeviceId, SoundClassList.Normalise(sound.SoundClass), sound.Confidence)); break;
            case BabyMonitorAcknowledgeEntry ack: inputs.Add(new BabyMonitorAcknowledgeInput(ack.At, ack.EpisodeId, ack.UserId)); break;
            case BabyMonitorTestEntry or BabyMonitorSessionStartedEntry: commands.Add(entry); break;
        }
        if (profile.CameraDeviceId is { } camera)
        {
            var reading = motionByCamera.GetValueOrDefault(camera);
            if (profile.Rules.MotionEnabled) inputs.Add(new BabyMonitorMotionInput(now, reading?.Available ?? false, reading?.Motion));
        }
        return inputs;
    }

    private BabyMonitorHealthStep RunHealth(BabyMonitorProfileSnapshot profile, BabyMonitorStoredState? stored, BabyMonitorSessionList sessionList,
        IReadOnlyDictionary<Guid, BabyMonitorMotionReading> motionByCamera, IReadOnlyDictionary<Guid, BabyMonitorVerdict> pictureVerdicts, DateTimeOffset now)
    {
        var healthReading = profile.CameraDeviceId is { } healthCamera ? motionByCamera.GetValueOrDefault(healthCamera) : null;
        BabyMonitorVerdict? availability = healthReading is null || healthReading.OperatorStopped ? null
            : healthReading.Available ? BabyMonitorVerdict.Ok : BabyMonitorVerdict.Failing;
        BabyMonitorVerdict? picture = null;
        if (profile.CameraDeviceId is { } pictureCamera && pictureVerdicts.TryGetValue(pictureCamera, out var taken)) picture = taken;
        var pictureGap = TimeSpan.FromSeconds(2.5 * options.Value.PictureProbeIntervalSeconds);
        var healthTimings = new BabyMonitorHealthTimings(TimeSpan.FromSeconds(options.Value.HealthFailingSeconds), AvailabilityGap, pictureGap);
        return BabyMonitorHealthMachine.Run(stored?.Health, profile.Rules.CameraDeviceId,
            new(sessionList.Live.Count > 0, healthReading?.OperatorStopped == true, availability, picture), healthTimings, now);
    }

    private static BabyMonitorMessage BuildEffectMessage(BabyMonitorProfileSnapshot profile, BabyMonitorEffect effect, DateTimeOffset now)
    {
        var episode = effect.Episode; var kind = effect.Kind switch { BabyMonitorEffectKind.Alert => BabyMonitorMessageKinds.Alert, BabyMonitorEffectKind.Reminder => BabyMonitorMessageKinds.Reminder, BabyMonitorEffectKind.Acknowledged => BabyMonitorMessageKinds.Acknowledged, BabyMonitorEffectKind.Ended => BabyMonitorMessageKinds.Ended, _ => BabyMonitorMessageKinds.Health };
        return effect.Kind switch
        {
            BabyMonitorEffectKind.Alert => new BabyMonitorMessage(profile.Id, kind, now)
            {
                ProfileName = profile.Name, EpisodeId = episode?.Id, RingCount = episode?.RingCount,
                Trigger = episode?.Trigger == BabyMonitorTrigger.Sound ? BabyMonitorTriggers.Sound : BabyMonitorTriggers.Motion,
                SoundClass = episode?.SoundClass
            },
            BabyMonitorEffectKind.Reminder => new BabyMonitorMessage(profile.Id, kind, now) { EpisodeId = episode?.Id, RingCount = episode?.RingCount },
            BabyMonitorEffectKind.Acknowledged => new BabyMonitorMessage(profile.Id, kind, now)
            {
                EpisodeId = episode?.Id, SubjectUserId = effect.UserId,
                SubjectDisplayName = effect.UserId is { } uid ? profile.Members.GetValueOrDefault(uid) : null
            },
            BabyMonitorEffectKind.Ended => new BabyMonitorMessage(profile.Id, kind, now) { EpisodeId = episode?.Id, Reason = effect.Reason },
            _ => new BabyMonitorMessage(profile.Id, kind, now) { Reason = effect.Reason }
        };
    }

    private static void AddTestMessages(List<BabyMonitorOutgoing> outgoing, BabyMonitorProfileSnapshot profile, List<BabyMonitorStreamEntry> commands, DateTimeOffset now)
    {
        foreach (var testEntry in commands.OfType<BabyMonitorTestEntry>())
        {
            if (now - testEntry.At <= BabyMonitorTimings.StaleInputAge)
            {
                var message = new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Test, now) { SessionId = testEntry.SessionId };
                outgoing.Add(new(message, BabyMonitorAudience.SessionOwner, SessionId: testEntry.SessionId, UserId: testEntry.UserId));
            }
        }
    }

    private static BabyMonitorRecentEvent[] RecentEvents(IReadOnlyList<BabyMonitorRecentEvent> old, IReadOnlyList<BabyMonitorEffect> effects, IReadOnlyList<BabyMonitorStreamEntry> commands, DateTimeOffset now)
    {
        var added = effects.Where(e => e.Kind is BabyMonitorEffectKind.Alert or BabyMonitorEffectKind.Acknowledged or BabyMonitorEffectKind.Ended)
            .Select(e => e.Kind switch
            {
                BabyMonitorEffectKind.Alert when e.Episode?.RingCount == 1 => new BabyMonitorRecentEvent(e.Episode.StartedAt, BabyMonitorRecentEventKinds.EpisodeStarted, e.Episode.Trigger == BabyMonitorTrigger.Sound ? BabyMonitorTriggers.Sound : BabyMonitorTriggers.Motion, e.Episode.SoundClass, null, null),
                BabyMonitorEffectKind.Acknowledged => new BabyMonitorRecentEvent(e.Episode?.AcknowledgedAt ?? now, BabyMonitorRecentEventKinds.Acknowledged, null, null, e.UserId, null),
                BabyMonitorEffectKind.Ended => new BabyMonitorRecentEvent(now, BabyMonitorRecentEventKinds.Ended, null, null, null, e.Reason),
                _ => null,
            }).Where(e => e is not null).Cast<BabyMonitorRecentEvent>();
        var sessions = commands.OfType<BabyMonitorSessionStartedEntry>().Select(entry => new BabyMonitorRecentEvent(entry.At,
            BabyMonitorRecentEventKinds.SessionStarted, null, null, entry.UserId, null));
        return added.Concat(sessions).Concat(old).OrderByDescending(e => e.At).Take(BabyMonitorStoredState.MaxRecent).ToArray();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Baby monitor camera health {Reason} raised for profile {ProfileId}.")]
    private static partial void LogCameraHealthRaised(ILogger logger, string reason, Guid profileId);
}
