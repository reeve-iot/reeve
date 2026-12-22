using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public enum MonitorLifecycle { Off, Starting, Running }

public enum MonitorPhase { Off, Starting, Active, Alarming, ConnectionLost }

public enum RingKind { Episode, Test, Lost }

public enum LossKind { NoServer, SignInRequired, EvaluatorStale, CameraOffline, NotListening, NoPicture, CameraHealth }

public enum StopReason { User, AutoStop, SignOut, OwnerChanged, Disabled, Revoked, SessionLimit, Orphaned }

public enum NoticeKind { Revoked, SessionLimit, ProfileChanged, MotionStuck, Reminder, Unanswered, TestRateLimited, TestFailed, WriteOutcome }

public sealed record HeardRing(Guid EpisodeId, int RingCount, TimeSpan At);

public sealed record MonitorRing(RingKind Kind, TimeSpan StartedAt, Guid? EpisodeId);

public sealed record MonitorLoss(LossKind Kind, TimeSpan Since, bool Alerts);

public sealed record MonitorSession
{
    public required Guid ProfileId { get; init; }
    public required string ProfileName { get; init; }
    public MonitorLifecycle Lifecycle { get; init; }
    public StopReason? LastStop { get; init; }

    public Guid? SessionId { get; init; }
    public int Seq { get; init; }
    public bool InFlight { get; init; }
    public TimeSpan NextRequestAt { get; init; }
    public TimeSpan Interval { get; init; }
    public int Failures { get; init; }
    public bool LastFailureUnauthorized { get; init; }

    public TimeSpan StartedAt { get; init; }
    public TimeSpan? LastContactAt { get; init; }
    public DateTimeOffset? StartServerTime { get; init; }
    public BabyMonitorStateResponse? LastState { get; init; }
    public TimeSpan? LastStateAt { get; init; }
    public bool EvaluatorStale { get; init; }
    public IReadOnlyList<string> CameraFaults { get; init; } = [];
    public bool DeadManForced { get; init; }
    public bool MotionStuckNoticed { get; init; }

    public DateTimeOffset? EpisodeAsOf { get; init; }
    public DateTimeOffset? LastStateVersion { get; init; }
    public Guid? OpenEpisodeId { get; init; }
    public bool OpenAcknowledged { get; init; }
    public string? OpenTrigger { get; init; }
    public string? OpenSoundClass { get; init; }
    public Guid? EndedEpisodeId { get; init; }
    public HeardRing? Heard { get; init; }
    public Guid? AckLocal { get; init; }
    public bool AckPending { get; init; }

    public Guid? RungEpisode { get; init; }

    public MonitorLoss? Loss { get; init; }
    public IReadOnlyList<LossKind> LossLatch { get; init; } = [];
    public TimeSpan? LossClearSince { get; init; }
    public bool LossRung { get; init; }
    public MonitorRing? Ring { get; init; }

    public MonitorPhase Phase => Lifecycle switch
    {
        MonitorLifecycle.Off => MonitorPhase.Off,
        _ when Ring is { Kind: not RingKind.Lost } => MonitorPhase.Alarming,
        _ when Loss is not null => MonitorPhase.ConnectionLost,
        MonitorLifecycle.Starting => MonitorPhase.Starting,
        _ => MonitorPhase.Active,
    };

    public static MonitorSession Off(Guid profileId, string profileName, StopReason? lastStop = null, int seq = 0)
        => new() { ProfileId = profileId, ProfileName = profileName, LastStop = lastStop, Seq = seq };
}

public sealed record MonitorTimings(
    TimeSpan LinkLossAfter,
    TimeSpan EvaluatorStaleAfter,
    TimeSpan RingCap,
    TimeSpan MinInterval,
    TimeSpan MaxInterval,
    IReadOnlyList<TimeSpan> RetryBackoff)
{
    public static MonitorTimings Default { get; } = new(
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)]);

    public TimeSpan AnswerWindow { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ProblemLatchClearAfter { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan? LossRingAfter { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan LossRingCap { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan CapOf(RingKind kind) => kind == RingKind.Lost ? LossRingCap : RingCap;

    public TimeSpan IntervalFor(int serverIntervalSeconds, int sessionTtlSeconds)
    {
        var ceiling = TimeSpan.FromSeconds(Math.Max(MinInterval.TotalSeconds, Math.Min(MaxInterval.TotalSeconds, sessionTtlSeconds / 3.0)));
        var asked = TimeSpan.FromSeconds(serverIntervalSeconds);
        return asked < MinInterval ? MinInterval : asked > ceiling ? ceiling : asked;
    }

    public TimeSpan BackoffAfter(int failures) => RetryBackoff[Math.Clamp(failures, 1, RetryBackoff.Count) - 1];
}
