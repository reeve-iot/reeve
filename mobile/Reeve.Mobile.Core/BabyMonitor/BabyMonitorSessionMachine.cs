using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorSessionMachine
{
    public static MonitorStep Reduce(MonitorSession s, MonitorInput input, TimeSpan now, MonitorTimings t, bool anotherRoomRings = false)
    {
        var fx = new List<MonitorEffect>();
        s = input switch
        {
            StartRequested start => OnStart(s, start, now),
            StartAnswered answer => OnStartAnswered(s, answer, now, t, fx),
            HeartbeatAnswered answer => OnHeartbeatAnswered(s, answer, now, t, fx),
            MessageArrived message when s.Lifecycle != MonitorLifecycle.Off => OnMessage(s, message.Message, now, t, fx),
            AcknowledgeRequested ack when s.Lifecycle != MonitorLifecycle.Off => OnAcknowledgeRequested(s, ack, fx),
            AcknowledgeAnswered ack => OnAcknowledgeAnswered(s, ack, fx),
            TestRequested when s is { Lifecycle: MonitorLifecycle.Running, SessionId: { } sid } => Emit(s, fx, new PostTestAlert(s.ProfileId, sid)),
            TestAnswered test when s.Lifecycle != MonitorLifecycle.Off => OnTestAnswered(s, test, now, fx),
            StopRequested stop => Stop(s, stop.Reason, fx),
            ConnectionRestored when s.Lifecycle != MonitorLifecycle.Off => s with { NextRequestAt = now },
            DeadManFired when s.Lifecycle != MonitorLifecycle.Off => s with { DeadManForced = true },
            _ => s,
        };
        return new MonitorStep(Settle(s, now, t, anotherRoomRings, fx), fx);
    }

    public static MonitorSession AfterRingInAnotherRoom(MonitorSession s, RingKind kind)
        => kind == RingKind.Lost
            ? s with { LossRung = s.LossRung || s.Loss is not null }
            : EndLossRing(s);

    private static MonitorSession OnStart(MonitorSession s, StartRequested start, TimeSpan now)
    {
        if (s.Lifecycle != MonitorLifecycle.Off)
        {
            return s;
        }

        var heard = start.Heard is { } h ? new HeardRing(h.EpisodeId, h.RingCount, now) : null;
        return MonitorSession.Off(s.ProfileId, start.ProfileName, seq: s.Seq) with
        {
            Lifecycle = MonitorLifecycle.Starting, StartedAt = now, NextRequestAt = now, Heard = heard,
        };
    }

    private static MonitorSession OnStartAnswered(MonitorSession s, StartAnswered answer, TimeSpan now, MonitorTimings t, List<MonitorEffect> fx)
    {
        if (answer.Seq != s.Seq || s.Lifecycle == MonitorLifecycle.Off)
        {
            if (answer.Outcome is { Kind: ApiOutcomeKind.Ok, Value: { } stray })
            {
                fx.Add(new DeleteSession(s.ProfileId, stray.SessionId));
            }

            return s;
        }

        s = s with { InFlight = false };
        switch (answer.Outcome.Kind)
        {
            case ApiOutcomeKind.Ok:
                var response = answer.Outcome.Value!;
                var interval = t.IntervalFor(response.HeartbeatIntervalSeconds, response.SessionTtlSeconds);
                s = s with
                {
                    Lifecycle = MonitorLifecycle.Running, SessionId = response.SessionId, Interval = interval,
                    StartServerTime = response.State.ServerTimeUtc, Failures = 0, NextRequestAt = now + interval,
                };
                return Contact(s, response.State, now, answer.ReceivedAt, t, fx);
            case ApiOutcomeKind.Disabled:
                return Stop(s, StopReason.Disabled, fx);
            case ApiOutcomeKind.ProfileGone or ApiOutcomeKind.AccessRevoked:
                return Stop(s, StopReason.Revoked, fx);
            case ApiOutcomeKind.SessionLimit:
                return Stop(s, StopReason.SessionLimit, fx);
            case ApiOutcomeKind.WriteRefused:
            case ApiOutcomeKind.WriteUnconfirmed:
                fx.Add(new ShowNotice(s.ProfileId, NoticeKind.WriteOutcome, "Monitoring is not running on this phone. Start it again when ready."));
                fx.Add(new RefreshProfiles(s.ProfileId));
                return Stop(s, StopReason.Orphaned, fx);
            default:
                return Failed(s, answer.Outcome.Kind, now, t);
        }
    }

    private static MonitorSession OnHeartbeatAnswered(MonitorSession s, HeartbeatAnswered answer, TimeSpan now, MonitorTimings t, List<MonitorEffect> fx)
    {
        if (answer.Seq != s.Seq || s.Lifecycle != MonitorLifecycle.Running)
        {
            return s;
        }

        s = s with { InFlight = false };
        switch (answer.Outcome.Kind)
        {
            case ApiOutcomeKind.Ok:
                s = Contact(s with { Failures = 0, NextRequestAt = now + s.Interval }, answer.Outcome.Value!, now, answer.ReceivedAt, t, fx);
                if (s is { AckPending: true, AckLocal: { } mine, OpenAcknowledged: false } && mine == s.OpenEpisodeId)
                {
                    fx.Add(new PostAcknowledge(s.ProfileId, mine));
                }

                return s;
            case ApiOutcomeKind.WriteUnconfirmed:
                fx.Add(new ContactSucceeded(s.ProfileId));
                return s with { Failures = 0, LastFailureUnauthorized = false, NextRequestAt = now + s.Interval };
            case ApiOutcomeKind.SessionUnknown:
                return s with
                {
                    SessionId = null, LastContactAt = now, LastFailureUnauthorized = false, Failures = 0, NextRequestAt = now,
                };
            case ApiOutcomeKind.AccessRevoked:
                return Stop(s, StopReason.Revoked, fx);
            case ApiOutcomeKind.Disabled:
                return Stop(s, StopReason.Disabled, fx);
            default:
                return Failed(s, answer.Outcome.Kind, now, t);
        }
    }

    private static MonitorSession Failed(MonitorSession s, ApiOutcomeKind kind, TimeSpan now, MonitorTimings t)
    {
        var failures = s.Failures + 1;
        return s with
        {
            Failures = failures,
            LastFailureUnauthorized = kind == ApiOutcomeKind.Unauthorized,
            NextRequestAt = now + t.BackoffAfter(failures),
        };
    }

    private static MonitorSession Contact(MonitorSession s, BabyMonitorStateResponse state, TimeSpan now, TimeSpan? receivedAt, MonitorTimings t, List<MonitorEffect> fx)
    {
        fx.Add(new ContactSucceeded(s.ProfileId));
        var version = state.EvaluatorLastCommittedAtUtc;
        var wentBack = version is { } v && s.LastStateVersion is { } last && v < last;
        var admitted = wentBack || (version is { } at ? s.EpisodeAsOf is not { } asOf || at >= asOf : s.EpisodeAsOf is null);
        var motionStuck = state.Health.Contains(BabyMonitorReasons.MotionStuck);
        if (motionStuck && !s.MotionStuckNoticed)
        {
            fx.Add(new ShowNotice(s.ProfileId, NoticeKind.MotionStuck, null));
        }

        s = s with
        {
            LastContactAt = now,
            LastFailureUnauthorized = false,
            DeadManForced = false,
            LastState = state,
            LastStateAt = receivedAt ?? now,
            StartServerTime = wentBack ? state.ServerTimeUtc : s.StartServerTime,
            CameraFaults = state.Health.Where(BabyMonitorLiveness.IsFault).ToArray(),
            MotionStuckNoticed = motionStuck,
        };
        s = s with { EvaluatorStale = BabyMonitorLiveness.IsEvaluatorStale(state, s.StartServerTime, t.EvaluatorStaleAfter) };
        if (admitted)
        {
            s = Reconcile(s, state.Episode, now, fx);
            if (version is not null)
            {
                s = s with { EpisodeAsOf = version };
            }
        }

        return version is null ? s : s with { LastStateVersion = version };
    }

    private static MonitorSession Reconcile(MonitorSession s, BabyMonitorEpisodeResponse? episode, TimeSpan now, List<MonitorEffect> fx)
    {
        if (episode is not null && episode.EpisodeId == s.EndedEpisodeId)
        {
            return s;
        }

        if (episode is null)
        {
            return EndEpisode(s);
        }

        s = Adopt(s, episode.EpisodeId);
        if (episode.Acknowledged)
        {
            return s with { OpenAcknowledged = true, AckPending = false };
        }

        s = s with { OpenAcknowledged = false, OpenTrigger = episode.Trigger, OpenSoundClass = episode.SoundClass };
        return s.AckLocal == episode.EpisodeId
            ? s
            : Offer(s, episode.EpisodeId, episode.RingCount, now, fx);
    }

    private static MonitorSession Adopt(MonitorSession s, Guid episodeId)
    {
        if (s.OpenEpisodeId == episodeId)
        {
            return s;
        }

        return EndEpisodeRing(s) with
        {
            EndedEpisodeId = s.OpenEpisodeId ?? s.EndedEpisodeId,
            OpenEpisodeId = episodeId, OpenAcknowledged = false, OpenTrigger = null, OpenSoundClass = null,
            Heard = s.Heard?.EpisodeId == episodeId ? s.Heard : null,
            AckLocal = null, AckPending = false, RungEpisode = null,
        };
    }

    private static MonitorSession EndEpisode(MonitorSession s)
        => EndEpisodeRing(s) with
        {
            EndedEpisodeId = s.OpenEpisodeId ?? s.EndedEpisodeId,
            OpenEpisodeId = null, OpenAcknowledged = false, OpenTrigger = null, OpenSoundClass = null,
            Heard = null, AckLocal = null, AckPending = false, RungEpisode = null,
        };

    private static MonitorSession EndEpisodeRing(MonitorSession s)
        => s.Ring is { Kind: RingKind.Episode } ? s with { Ring = null } : s;

    private static MonitorSession EndLossRing(MonitorSession s)
        => s.Ring is { Kind: RingKind.Lost } ? s with { Ring = null } : s;

    private static MonitorSession Offer(MonitorSession s, Guid episodeId, int ringCount, TimeSpan now, List<MonitorEffect> fx)
    {
        var heard = s.Heard is { } h && h.EpisodeId == episodeId ? h : null;
        if (heard is not null && heard.RingCount >= ringCount)
        {
            return s with { RungEpisode = episodeId };
        }

        var next = new HeardRing(episodeId, ringCount, heard?.At ?? now);
        if (heard is not null)
        {
            fx.Add(new ShowNotice(s.ProfileId, NoticeKind.Unanswered, null));
            return s with { Heard = next, RungEpisode = episodeId };
        }

        fx.Add(new RingStarted(s.ProfileId, RingKind.Episode, episodeId));
        return s with { Heard = next, RungEpisode = episodeId, Ring = new MonitorRing(RingKind.Episode, now, episodeId) };
    }

    private static MonitorSession OnMessage(MonitorSession s, BabyMonitorMessage m, TimeSpan now, MonitorTimings t, List<MonitorEffect> fx)
    {
        var episode = m.Kind switch
        {
            BabyMonitorMessageKinds.Alert or BabyMonitorMessageKinds.Reminder => m.RingCount is null ? null : m.EpisodeId,
            BabyMonitorMessageKinds.Acknowledged or BabyMonitorMessageKinds.Ended => m.EpisodeId,
            _ => null,
        };
        if (episode is { } named)
        {
            if (named == s.EndedEpisodeId || !Admits(s, m.SentAtUtc, now, t))
            {
                NoticeProfileChangedIfEnded(s, m, fx);

                return s;
            }

            s = s with { EpisodeAsOf = m.SentAtUtc };
        }

        switch (m.Kind)
        {
            case BabyMonitorMessageKinds.Alert when m is { EpisodeId: { } id, RingCount: { } rc }:
                return OnAlertMessage(s, m, id, rc, now, fx);
            case BabyMonitorMessageKinds.Reminder when m is { EpisodeId: { } id, RingCount: { } rc }:
                return OnReminderMessage(s, id, rc, now, fx);
            case BabyMonitorMessageKinds.Acknowledged when m.EpisodeId is { } id:
                return Adopt(s, id) with { OpenAcknowledged = true, AckPending = false };
            case BabyMonitorMessageKinds.Ended when m.EpisodeId is { } id && (s.OpenEpisodeId is null || s.OpenEpisodeId == id):
                s = EndEpisode(s) with { EndedEpisodeId = id };
                NoticeProfileChangedWhen(s, m, fx);

                return s;
            case BabyMonitorMessageKinds.Revoked:
                return Stop(s, StopReason.Revoked, fx);
            case BabyMonitorMessageKinds.Test when m.SessionId is { } sid && sid == s.SessionId && s.Ring is not { Kind: RingKind.Episode }:
                fx.Add(new RingStarted(s.ProfileId, RingKind.Test, null));
                return s with { Ring = new MonitorRing(RingKind.Test, now, null) };
            default:
                return s;
        }
    }

    private static void NoticeProfileChangedIfEnded(MonitorSession s, BabyMonitorMessage m, List<MonitorEffect> fx)
    {
        if (m.Kind == BabyMonitorMessageKinds.Ended)
        {
            NoticeProfileChangedWhen(s, m, fx);
        }
    }

    private static void NoticeProfileChangedWhen(MonitorSession s, BabyMonitorMessage m, List<MonitorEffect> fx)
    {
        if (m.Reason == BabyMonitorReasons.ProfileChanged)
        {
            fx.Add(new ShowNotice(s.ProfileId, NoticeKind.ProfileChanged, null));
            fx.Add(new RefreshProfiles(s.ProfileId));
        }
    }

    private static MonitorSession OnAlertMessage(MonitorSession s, BabyMonitorMessage m, Guid id, int rc, TimeSpan now, List<MonitorEffect> fx)
    {
        s = Adopt(s, id);
        if (s.OpenAcknowledged || s.AckLocal == id)
        {
            return s;
        }

        s = s with { OpenTrigger = m.Trigger ?? s.OpenTrigger, OpenSoundClass = m.SoundClass ?? s.OpenSoundClass };
        return Offer(s, id, rc, now, fx);
    }

    private static MonitorSession OnReminderMessage(MonitorSession s, Guid id, int rc, TimeSpan now, List<MonitorEffect> fx)
    {
        s = Adopt(s, id) with { OpenAcknowledged = true, AckPending = false };
        if (s.Heard is { } known && known.EpisodeId == id && known.RingCount >= rc)
        {
            return s;
        }

        fx.Add(new ShowNotice(s.ProfileId, NoticeKind.Reminder, null));
        return s with { Heard = new HeardRing(id, rc, s.Heard?.EpisodeId == id ? s.Heard.At : now) };
    }

    private static bool Admits(MonitorSession s, DateTimeOffset sentAt, TimeSpan now, MonitorTimings t)
    {
        if (s.LastState is { } last && s.LastStateAt is { } at && sentAt > last.ServerTimeUtc + (now - at) + t.AnswerWindow)
        {
            return false;
        }

        return s.EpisodeAsOf is not { } asOf || sentAt >= asOf;
    }

    private static MonitorSession OnAcknowledgeRequested(MonitorSession s, AcknowledgeRequested ack, List<MonitorEffect> fx)
    {
        if (ack.EpisodeId is not { } named)
        {
            return s.Ring is { Kind: not RingKind.Episode } ? s with { Ring = null } : s;
        }

        if (named != s.OpenEpisodeId)
        {
            return s;
        }

        if (s.Ring is { Kind: not RingKind.Episode })
        {
            return s with { Ring = null };
        }

        if (s is { OpenEpisodeId: { } e } && s.AckLocal != e)
        {
            if (s.OpenAcknowledged)
            {
                return s with { AckLocal = e, Ring = null };
            }

            fx.Add(new PostAcknowledge(s.ProfileId, e));
            return s with { AckLocal = e, AckPending = true, Ring = null };
        }

        return s with { Ring = null };
    }

    private static MonitorSession OnAcknowledgeAnswered(MonitorSession s, AcknowledgeAnswered ack, List<MonitorEffect> fx)
    {
        if (s.Lifecycle == MonitorLifecycle.Off || ack.EpisodeId != s.AckLocal)
        {
            return s;
        }

        return ack.Kind switch
        {
            ApiOutcomeKind.Ok or ApiOutcomeKind.EpisodeNotCurrent => s with { AckPending = false },
            ApiOutcomeKind.Disabled => Stop(s, StopReason.Disabled, fx),
            ApiOutcomeKind.ProfileGone or ApiOutcomeKind.AccessRevoked => Stop(s, StopReason.Revoked, fx),
            _ => s,
        };
    }

    private static MonitorSession OnTestAnswered(MonitorSession s, TestAnswered test, TimeSpan now, List<MonitorEffect> fx)
    {
        switch (test.Kind)
        {
            case ApiOutcomeKind.Ok:
            case ApiOutcomeKind.WriteUnconfirmed:
                return s;
            case ApiOutcomeKind.RateLimited:
                fx.Add(new ShowNotice(s.ProfileId, NoticeKind.TestRateLimited, null));
                return s;
            case ApiOutcomeKind.Disabled:
                return Stop(s, StopReason.Disabled, fx);
            case ApiOutcomeKind.ProfileGone or ApiOutcomeKind.AccessRevoked:
                return Stop(s, StopReason.Revoked, fx);
            default:
                fx.Add(new ShowNotice(s.ProfileId, NoticeKind.TestFailed, null));
                return s with { NextRequestAt = now };
        }
    }

    private static MonitorSession Stop(MonitorSession s, StopReason reason, List<MonitorEffect> fx)
    {
        if (s.Lifecycle == MonitorLifecycle.Off)
        {
            return s;
        }

        if (s.SessionId is { } sid && reason is not (StopReason.OwnerChanged or StopReason.Disabled))
        {
            fx.Add(new DeleteSession(s.ProfileId, sid));
        }

        if (reason is StopReason.Revoked or StopReason.SessionLimit)
        {
            fx.Add(new ShowNotice(s.ProfileId, reason == StopReason.Revoked ? NoticeKind.Revoked : NoticeKind.SessionLimit, null));
        }

        fx.Add(new SessionStopped(s.ProfileId, reason));
        return MonitorSession.Off(s.ProfileId, s.ProfileName, reason, s.Seq + 1);
    }

    private static MonitorSession Settle(MonitorSession s, TimeSpan now, MonitorTimings t, bool anotherRoomRings, List<MonitorEffect> fx)
    {
        if (s.Lifecycle == MonitorLifecycle.Off)
        {
            return s;
        }

        if (s.Ring is { } ring && now - ring.StartedAt >= t.CapOf(ring.Kind))
        {
            s = s with { Ring = null };
        }

        s = SettleLossRing(SettleLoss(s, now, t), now, t, anotherRoomRings, fx);
        if (!s.InFlight && now >= s.NextRequestAt)
        {
            var seq = s.Seq + 1;
            fx.Add(s.SessionId is { } sid ? new PutHeartbeat(s.ProfileId, sid, seq) : new PostSession(s.ProfileId, seq));
            s = s with { Seq = seq, InFlight = true };
        }

        return s;
    }

    private static MonitorSession SettleLoss(MonitorSession s, TimeSpan now, MonitorTimings t)
    {
        if (s.LossClearSince is { } since && now - since >= t.ProblemLatchClearAfter)
        {
            s = s with { LossLatch = [], LossClearSince = null, LossRung = false };
        }

        var cause = LossCause(s, now, t);
        s = s with
        {
            Loss = cause switch
            {
                null => null,
                { } kind when s.Loss is null => new MonitorLoss(kind, now, !s.LossLatch.Contains(kind)),
                { } kind when s.Loss.Kind != kind => s.Loss with { Kind = kind, Alerts = !s.LossLatch.Contains(kind) },
                _ => s.Loss,
            },
        };

        if (s.Loss is { } loss)
        {
            return s.LossLatch.Contains(loss.Kind)
                ? s with { LossClearSince = null }
                : s with { LossLatch = [.. s.LossLatch, loss.Kind], LossClearSince = null };
        }

        return s.LossLatch.Count > 0 ? s with { LossClearSince = s.LossClearSince ?? now } : s;
    }

    private static MonitorSession SettleLossRing(MonitorSession s, TimeSpan now, MonitorTimings t, bool anotherRoomRings, List<MonitorEffect> fx)
    {
        if (s.Loss is not { } loss)
        {
            return EndLossRing(s);
        }

        if (s.LossRung || s.Ring is not null || anotherRoomRings || t.LossRingAfter is not { } after || now - loss.Since < after)
        {
            return s;
        }

        fx.Add(new RingStarted(s.ProfileId, RingKind.Lost, null));
        return s with { LossRung = true, Ring = new MonitorRing(RingKind.Lost, now, null) };
    }

    private static LossKind? LossCause(MonitorSession s, TimeSpan now, MonitorTimings t)
    {
        if (now - (s.LastContactAt ?? s.StartedAt) >= t.LinkLossAfter)
        {
            return s.LastFailureUnauthorized ? LossKind.SignInRequired : LossKind.NoServer;
        }

        if (s.DeadManForced) return LossKind.NoServer;
        if (s.EvaluatorStale) return LossKind.EvaluatorStale;
        return BabyMonitorLiveness.CameraLoss(s.CameraFaults);
    }

    private static MonitorSession Emit(MonitorSession s, List<MonitorEffect> fx, MonitorEffect effect)
    {
        fx.Add(effect);
        return s;
    }
}
