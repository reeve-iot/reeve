namespace Reeve.Application.Bootstrap;

public sealed record ReplicaBootStateRow(
    string ReplicaId,
    int ConsecutiveFailures,
    DateTimeOffset? LastSuccessfulBootUtc,
    DateTimeOffset? LastFailureUtc,
    string? LastFailureReason,
    DateTimeOffset? LastSeenLiveUtc = null);

public interface IReplicaBootStateStore
{
    Task<IReadOnlyList<ReplicaBootStateRow>> ReadAllAsync(CancellationToken cancellationToken = default);

    Task<bool> ResetFailuresAsync(string replicaId, CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default);

    Task<bool> RemoveIfUnchangedAsync(ReplicaBootStateRow expected, CancellationToken cancellationToken = default);

    Task MarkSeenLiveAsync(IReadOnlyCollection<string> replicaIds, DateTimeOffset at, CancellationToken cancellationToken = default);
}
