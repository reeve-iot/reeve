using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>The phone's stable installation id; one live session per profile, installation and user.</summary>
public sealed record BabyMonitorStartSessionRequest([Required, StringLength(64), RegularExpression("^[A-Za-z0-9_-]+$")] string InstallationId);
public sealed record BabyMonitorMyProfileResponse(Guid Id, string Name, Guid CameraDeviceId, string CameraName, bool CanControlCamera, bool CameraAccessTimeLimited);
public sealed record BabyMonitorEpisodeResponse(Guid EpisodeId, DateTimeOffset StartedAtUtc, string Trigger, string? SoundClass, DateTimeOffset LastActivityAtUtc, int RingCount, bool Acknowledged, Guid? AcknowledgedByUserId, string? AcknowledgedByDisplayName);
public sealed record BabyMonitorRecentEventResponse(DateTimeOffset AtUtc, string Kind, string? Trigger, string? SoundClass, Guid? UserId, string? UserDisplayName, string? Reason);
public sealed record BabyMonitorStateResponse(Guid ProfileId, DateTimeOffset ServerTimeUtc, DateTimeOffset? EvaluatorAliveAtUtc, BabyMonitorEpisodeResponse? Episode, IReadOnlyCollection<string> Health, IReadOnlyCollection<BabyMonitorRecentEventResponse> RecentEvents)
{
    public DateTimeOffset? EvaluatorLastCommittedAtUtc { get; init; }
}
public sealed record BabyMonitorSessionResponse(Guid SessionId, int HeartbeatIntervalSeconds, int SessionTtlSeconds, BabyMonitorStateResponse State);

/// <summary>The babyMonitor hub message; clients without a session for the profile ignore it.</summary>
public sealed record BabyMonitorMessage(Guid ProfileId, string Kind, DateTimeOffset SentAtUtc)
{
    public const string HubMethod = "babyMonitor";
    public string? ProfileName { get; init; }
    public Guid? EpisodeId { get; init; }
    public int? RingCount { get; init; }
    public string? Trigger { get; init; }
    public string? SoundClass { get; init; }
    public string? Reason { get; init; }
    public Guid? SubjectUserId { get; init; }
    public string? SubjectDisplayName { get; init; }
    public Guid? SessionId { get; init; }
}

public static class BabyMonitorMessageKinds
{
    public const string Alert = "alert", Reminder = "reminder", Acknowledged = "acknowledged", Ended = "ended", Health = "health", Revoked = "revoked", Test = "test";
}
public static class BabyMonitorReasons
{
    public const string Quiet = "quiet", ProfileChanged = "profile-changed", MotionStuck = "motion-stuck", Access = "access", CameraOffline = "camera-offline", NoPicture = "no-picture", NotListening = "not-listening";
}
public static class BabyMonitorTriggers { public const string Sound = "sound", Motion = "motion"; }
public static class BabyMonitorRecentEventKinds
{
    public const string EpisodeStarted = "episode-started", Acknowledged = "acknowledged", Ended = "ended", SessionStarted = "session-started";
}
