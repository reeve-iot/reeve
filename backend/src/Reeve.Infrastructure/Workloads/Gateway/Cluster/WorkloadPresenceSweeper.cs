using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed partial class WorkloadPresenceSweeper(
    IWorkloadPresenceStore presence,
    IWorkloadPresenceNotifier notifier,
    IWorkloadClock clock,
    ILogger<WorkloadPresenceSweeper> logger)
{
    private bool _storeFaulted;
    private DateTimeOffset _answeringSince = DateTimeOffset.MinValue;

    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        IReadOnlyList<WorkloadPresenceEntry> entries;
        try
        {
            entries = await presence.GetAllAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _storeFaulted = true;
            logger.LogWarning(ex, "Workload presence could not be read; no session is evicted for missed heartbeats until it has answered for a whole liveness window.");
            return 0;
        }

        if (_storeFaulted)
        {
            _storeFaulted = false;
            _answeringSince = now;
        }

        var evicted = 0;

        foreach (var entry in entries)
        {
            if (!IsStale(entry, now, out var tokenExpired))
            {
                continue;
            }

            try
            {
                var removed = await presence.RemoveIfSessionAsync(entry.InstanceId, entry.SessionId, cancellationToken).ConfigureAwait(false);
                if (!removed)
                {
                    continue;
                }

                evicted++;
                await AnnounceEvictionAsync(entry, now, tokenExpired, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to evict stale workload presence for instance {InstanceId}; will retry next sweep.", entry.InstanceId);
            }
        }

        return evicted;
    }

    private bool IsStale(WorkloadPresenceEntry entry, DateTimeOffset now, out bool tokenExpired)
    {
        var heardFrom = entry.LastHeartbeatUtc > _answeringSince ? entry.LastHeartbeatUtc : _answeringSince;
        var missedHeartbeats = HeartbeatPolicy.IsTimedOut(heardFrom, now, entry.HeartbeatSeconds);
        tokenExpired = entry.TokenExpiresAtUtc is { } expiry && now >= expiry;
        return missedHeartbeats || tokenExpired;
    }

    private async Task AnnounceEvictionAsync(
        WorkloadPresenceEntry entry, DateTimeOffset now, bool tokenExpired, CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var evictionReason = tokenExpired ? "token expired" : $"missed heartbeats since {entry.LastHeartbeatUtc:o}";
            LogOfflineEvicted(logger, entry.InstanceId, entry.SessionId, entry.ReplicaId, evictionReason);
        }

        await notifier.EmitAsync(
            new WorkloadPresenceEvent(
                WorkloadPresenceEventKind.HeartbeatTimeout,
                entry.InstanceId,
                entry.SessionId,
                entry.ReplicaId,
                entry.SpecHash,
                entry.AppVersion,
                now),
            cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Server-owned Offline: workload instance {InstanceId} (session {SessionId} on replica {ReplicaId}) evicted ({Reason}); marked Offline.")]
    private static partial void LogOfflineEvicted(ILogger logger, Guid instanceId, Guid sessionId, string replicaId, string reason);
}
