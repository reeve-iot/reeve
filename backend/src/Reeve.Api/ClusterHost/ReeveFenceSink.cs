using Reeve.Cluster;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.ClusterHost;

internal sealed partial class ReeveFenceSink(
    ClusterConnections connections, ReplicaEligibility eligibility, ILogger<ReeveFenceSink> logger) : IFenceSink
{
    public ValueTask AbortConnectionsAsync(CancellationToken cancellationToken)
    {
        eligibility.Fence();
        LogFenced(logger, connections.AbortAll());
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "This replica is fenced: it aborted {Connections} open connections and stops its cluster work until it rejoins.")]
    private static partial void LogFenced(ILogger logger, int connections);
}
