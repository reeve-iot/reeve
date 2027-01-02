using Reeve.Api.Contracts.Changes;

namespace Reeve.Infrastructure.Changes;

public interface IReplicaChangeFollower
{
    IReadOnlySet<ChangeKind> Kinds { get; }

    Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct);

    Task ReconcileAsync(CancellationToken ct);
}

public interface IWriterChangeFollower
{
    IReadOnlySet<ChangeKind> Kinds { get; }

    Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct);
}
