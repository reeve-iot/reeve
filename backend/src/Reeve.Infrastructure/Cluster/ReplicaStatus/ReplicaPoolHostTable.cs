using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed partial class ReplicaPoolHostTable(
    IReplicaRosterReader roster,
    LocalHostedPools local,
    ReplicaProcessIdentity process,
    ILogger<ReplicaPoolHostTable> logger) : IPoolHostTable
{
    public async Task<PoolHosts> ReadAsync(CancellationToken cancellationToken = default)
    {
        ReplicaRoster read;
        try
        {
            read = await roster.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRosterUnreadable(logger, exception);
            return PoolHosts.NotKnown;
        }

        var hosts = new Dictionary<string, PoolHost>(StringComparer.Ordinal);
        foreach (var replicaId in read.Running.Where(read.LeaseLive.Contains).Where(id => !string.Equals(id, read.Self, StringComparison.Ordinal)))
        {
            if (read.Reports.GetValueOrDefault(replicaId) is not { HostedPools: { } hosted } report)
            {
                continue;
            }

            foreach (var pool in hosted)
            {
                var host = new PoolHost(pool.PoolId, replicaId, report.ProcessId, pool.PoolReplicaId, pool.SinceUtc, pool.Build, pool.Instances);
                if (!hosts.TryGetValue(pool.PoolId, out var held) || Later(host, held))
                {
                    hosts[pool.PoolId] = host;
                }
            }
        }

        foreach (var pool in local.Current())
        {
            hosts[pool.PoolId] = new PoolHost(pool.PoolId, read.Self, process.Local.ProcessId, pool.PoolReplicaId, pool.SinceUtc, pool.Build, pool.Instances);
        }

        return PoolHosts.Of(hosts.Values);
    }

    private static bool Later(PoolHost candidate, PoolHost held) =>
        candidate.SinceUtc != held.SinceUtc
            ? candidate.SinceUtc > held.SinceUtc
            : string.CompareOrdinal(candidate.HostReplicaId, held.HostReplicaId) < 0;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cluster roster could not be read; the hosts of the pools are not known.")]
    private static partial void LogRosterUnreadable(ILogger logger, Exception exception);
}
