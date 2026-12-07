using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;

namespace Reeve.Application.ReplicaStatus;

public sealed partial class ReplicaBootStatePruner(
    IReplicaBootStateStore bootState,
    IReplicaRosterReader rosterReader,
    ISystemClock clock,
    ILogger<ReplicaBootStatePruner> logger)
{
    public async Task<int> PruneAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        try
        {
            var cutoff = clock.UtcNow - retention;
            var old = (await bootState.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                .Where(row => ReplicaRoster.LastActivity(row) is { } active && active < cutoff)
                .ToArray();
            if (old.Length == 0)
                return 0;

            var roster = await rosterReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var pruned = 0;
            foreach (var row in old.Where(row => !roster.IsExpected(row.ReplicaId)))
            {
                if (await bootState.RemoveIfUnchangedAsync(row, cancellationToken).ConfigureAwait(false))
                    pruned++;
            }

            if (pruned > 0)
                LogRowsPruned(logger, pruned, retention);
            return pruned;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Boot-state pruning failed; the next pass retries.");
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} boot-state rows of replicas with no sign of life for {Retention}.")]
    private static partial void LogRowsPruned(ILogger logger, int count, TimeSpan retention);
}
