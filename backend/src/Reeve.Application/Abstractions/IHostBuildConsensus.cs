namespace Reeve.Application.Abstractions;

public interface IHostBuildConsensus
{
    Task<HostBuildSplit?> FindSplitAsync(CancellationToken cancellationToken);
}

public sealed record HostBuildSplit(
    string Description, bool IsReadFault = false, bool IsMissingSelf = false, IReadOnlyList<HostBuildGroup>? Builds = null);

public sealed record HostBuildGroup(string? Version, int Replicas);
