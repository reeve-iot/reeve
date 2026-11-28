using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed class AppliedSnapshotDeclarations(IEnumerable<IAppliedSnapshotDeclaration> declarations) : IAppliedSnapshotDeclarations
{
    private readonly IReadOnlyList<IAppliedSnapshotDeclaration> declarations = declarations.OrderBy(item => item.Feature, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<DeclaredSnapshotStatus> Current() => declarations.Select(item => item.Status()).ToArray();
}
