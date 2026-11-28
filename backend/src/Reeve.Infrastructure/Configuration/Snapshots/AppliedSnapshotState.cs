using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public sealed record InstalledSnapshot(
    string Feature,
    int Version,
    string Sha,
    object? Record,
    IReadOnlyList<UnresolvedSnapshotReference> Unresolved,
    string? Problem);

public sealed class AppliedSnapshotState(IReadOnlyDictionary<string, InstalledSnapshot> features)
{
    public IReadOnlyDictionary<string, InstalledSnapshot> Features { get; } = features;

    public IReadOnlyDictionary<string, DateTimeOffset> Released { get; init; } = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
}
