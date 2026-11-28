using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;

namespace Reeve.Application.ReplicaStatus;

public sealed class ReplicaLivenessStamper(
    IReplicaBootStateStore bootState,
    IReplicaRosterReader rosterReader,
    ISystemClock clock,
    ILogger<ReplicaLivenessStamper> logger)
{
    public async Task StampAsync(CancellationToken cancellationToken)
    {
        try
        {
            var roster = await rosterReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            await bootState.MarkSeenLiveAsync(roster.LiveNow, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica liveness was not recorded; the next pass retries.");
        }
    }
}
