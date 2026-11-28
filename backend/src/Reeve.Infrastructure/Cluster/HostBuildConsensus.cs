using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Cluster;

public sealed class HostBuildConsensus(
    IClusterStatus status,
    IReplicaIdentity identity,
    IAppVersionProvider appVersion,
    TimeProvider time,
    ILogger<HostBuildConsensus> logger) : IHostBuildConsensus
{
    public async Task<HostBuildSplit?> FindSplitAsync(CancellationToken cancellationToken)
    {
        var own = appVersion.InformationalVersion;
        IReadOnlyList<ClusterMemberStatus> counted;
        try
        {
            var read = await ClusterStatusReads.ReadBoundedAsync(status, time, cancellationToken).ConfigureAwait(false);
            counted = read.Members.Where(ReplicaCounted.IsCounted).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Host build consensus: the cluster members could not be read; treating the fleet as split.");
            return new HostBuildSplit(
                $"The host builds of the live replicas could not be read, so this replica ({own}) cannot tell whether they match.",
                IsReadFault: true);
        }

        if (!counted.Any(m => string.Equals(m.ReplicaId, identity.ReplicaId, StringComparison.Ordinal)))
        {
            logger.LogWarning("Host build consensus: the cluster members omitted replica {ReplicaId}; treating the fleet as split.", identity.ReplicaId);
            return new HostBuildSplit(
                "Live membership does not include this replica, so host build consensus cannot be confirmed.",
                IsReadFault: true, IsMissingSelf: true);
        }

        var others = counted
            .Where(m => !string.Equals(m.Version, own, StringComparison.Ordinal))
            .Select(m => $"{m.ReplicaId} on {m.Version}")
            .ToList();
        if (others.Count == 0)
        {
            return null;
        }

        var builds = counted
            .GroupBy(m => m.Version, StringComparer.Ordinal)
            .Select(group => new HostBuildGroup(group.Key, group.Count()))
            .ToList();
        return new HostBuildSplit(
            $"The live replicas run different host builds: this one runs {own}, {string.Join(", ", others)}.", Builds: builds);
    }
}
