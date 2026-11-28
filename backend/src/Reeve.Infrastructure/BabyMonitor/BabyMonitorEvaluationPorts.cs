using Reeve.Application.BabyMonitor.Evaluation;

namespace Reeve.Infrastructure.BabyMonitor;

public enum BabyMonitorCommitOutcome { Lost, Committed }
public sealed record BabyMonitorStateRead(string? Raw, BabyMonitorStoredState? State);
public interface IBabyMonitorStateStore
{
    Task<BabyMonitorStateRead> ReadAsync(Guid profileId, CancellationToken ct);
    Task<BabyMonitorCommitOutcome> TryCommitAsync(Guid profileId, string? expectedRaw, BabyMonitorStoredState next, TimeSpan ttl, IReadOnlyCollection<Guid> lapsedSessionIds, CancellationToken ct);
    Task<bool> TryDeleteIdleAsync(Guid profileId, string? expectedRaw, CancellationToken ct);
    Task MarkAliveAsync(DateTimeOffset now, CancellationToken ct);
}
public abstract record BabyMonitorStreamEntry(string Id, DateTimeOffset At);
public sealed record BabyMonitorSoundEntry(string Id, DateTimeOffset At, Guid CameraDeviceId, string SoundClass, double? Confidence) : BabyMonitorStreamEntry(Id, At);
public sealed record BabyMonitorAcknowledgeEntry(string Id, DateTimeOffset At, Guid EpisodeId, Guid UserId) : BabyMonitorStreamEntry(Id, At);
public sealed record BabyMonitorTestEntry(string Id, DateTimeOffset At, Guid SessionId, Guid UserId) : BabyMonitorStreamEntry(Id, At);
public sealed record BabyMonitorSessionStartedEntry(string Id, DateTimeOffset At, Guid SessionId, Guid UserId) : BabyMonitorStreamEntry(Id, At);
public sealed record BabyMonitorUnknownEntry(string Id, DateTimeOffset At) : BabyMonitorStreamEntry(Id, At);
public interface IBabyMonitorStream
{
    Task<IReadOnlyList<BabyMonitorStreamEntry>> ReadAfterAsync(Guid profileId, string cursor, int count, CancellationToken ct);
    Task AppendSoundAsync(IReadOnlyCollection<Guid> profileIds, Guid cameraDeviceId, string soundClass, double? confidence, CancellationToken ct);
    Task AppendAcknowledgeAsync(Guid profileId, Guid episodeId, Guid userId, CancellationToken ct);
    Task AppendTestAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct);
    Task AppendSessionStartedAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct);
}
