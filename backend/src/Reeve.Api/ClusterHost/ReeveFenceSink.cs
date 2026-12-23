using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.ClusterHost;

internal sealed partial class ReeveFenceSink(ReplicaEligibility eligibility, ILogger<ReeveFenceSink> logger) : IFenceSink
{
    public ValueTask AbortConnectionsAsync(CancellationToken cancellationToken)
    {
        eligibility.Fence();
        LogFenced(logger);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "This replica is fenced: it stops its cluster work until it rejoins.")]
    private static partial void LogFenced(ILogger logger);
}
