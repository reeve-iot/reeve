namespace Reeve.Application.Configuration.Snapshots;

public sealed record AppliedSnapshotActiveVersion(int Version, string Sha, DateTimeOffset ActivatedAtUtc);

public sealed record AppliedSnapshotFeatureStatus(
    string Feature,
    AppliedSnapshotActiveVersion? Active,
    string? PendingSha,
    string? PendingCode,
    string? PendingReason,
    DateTimeOffset? PendingSinceUtc,
    string? EffectsError,
    DateTimeOffset? EffectsFailingSinceUtc,
    string? ReleasedBy,
    DateTimeOffset? ReleasedAtUtc);

public interface IAppliedSnapshotStatusReader
{
    Task<IReadOnlyList<AppliedSnapshotFeatureStatus>> ReadAsync(CancellationToken cancellationToken = default);
}
