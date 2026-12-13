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
    private int unreadable;

    public async Task<PoolHosts> ReadAsync(CancellationToken cancellationToken = default)
    {
        ReplicaRoster read;
        try
        {
            read = await roster.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref unreadable, 1) == 0)
            {
                LogRosterUnreadable(logger, exception);
            }
            else
            {
                LogRosterStillUnreadable(logger, exception);
            }

            return PoolHosts.NotKnown;
        }

        if (Interlocked.Exchange(ref unreadable, 0) == 1)
        {
            LogRosterReadable(logger);
        }

        var hosts = CountedPoolHosts.Of(read);

        foreach (var pool in local.Current())
        {
            hosts[pool.PoolId] = new PoolHost(pool.PoolId, read.Self, process.Local.ProcessId, pool.PoolReplicaId, pool.SinceUtc, pool.Build, pool.Instances, pool.FeedSubscribed ?? false);
        }

        return PoolHosts.Of(hosts.Values);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cluster roster could not be read; the hosts of the pools are not known.")]
    private static partial void LogRosterUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The cluster roster still cannot be read; the hosts of the pools are not known.")]
    private static partial void LogRosterStillUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The cluster roster can be read again; the hosts of the pools are known.")]
    private static partial void LogRosterReadable(ILogger logger);
}
