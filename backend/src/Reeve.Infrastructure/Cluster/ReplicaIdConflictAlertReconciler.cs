using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Alerts;
using Reeve.Application.Abstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaIdConflictAlertReconciler(
    IConnectionMultiplexer redis,
    IOpenAlertReader openAlerts,
    IAlertRegistry alerts,
    ISystemClock clock,
    IOptions<CoordinationOptions> options,
    TimeProvider timeProvider,
    ILogger<ReplicaIdConflictAlertReconciler> logger)
{
    private const string Kind = "cluster.replica_id_conflict";
    private static readonly TimeSpan MaximumObservationGap = TimeSpan.FromSeconds(45);

    private sealed class IdProgress(TimeProvider timeProvider, TimeSpan peerGrace)
    {
        public ReplicaIdProgressTracker Tracker { get; } = new(timeProvider, peerGrace);
        public long? AtMostOneSince { get; set; }
    }

    private readonly Dictionary<string, IdProgress> progressByReplicaId = new(StringComparer.Ordinal);
    private long? lastPassAt;

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var passStartedAt = timeProvider.GetTimestamp();
        if (lastPassAt is { } previousPass
            && timeProvider.GetElapsedTime(previousPass, passStartedAt) > MaximumObservationGap)
            progressByReplicaId.Clear();
        lastPassAt = passStartedAt;

        IReadOnlyList<OpenAlertRef> open;
        try
        {
            open = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            progressByReplicaId.Clear();
            logger.LogWarning(exception, "Replica id conflict reconciliation skipped: open alerts could not be read.");
            return;
        }

        var database = redis.GetDatabase();
        foreach (var alert in open)
            await ReconcileAlertAsync(alert, database, cancellationToken).ConfigureAwait(false);

        var openIds = open.Select(item => item.Parameters.GetValueOrDefault("replicaId"))
            .Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        foreach (var retired in progressByReplicaId.Keys.Where(id => !openIds.Contains(id)).ToArray())
            progressByReplicaId.Remove(retired);
    }

    private async Task ReconcileAlertAsync(OpenAlertRef alert, IDatabase database, CancellationToken cancellationToken)
    {
        if (!alert.Parameters.TryGetValue("replicaId", out var replicaId) || string.IsNullOrWhiteSpace(replicaId))
            return;

        var claims = await ReadClaimsAsync(alert, replicaId, database, cancellationToken).ConfigureAwait(false);
        if (claims is null)
            return;

        var tracker = progressByReplicaId.GetValueOrDefault(replicaId);
        if (tracker is null)
        {
            tracker = new IdProgress(timeProvider, options.Value.PeerGrace);
            progressByReplicaId[replicaId] = tracker;
        }

        var snapshot = tracker.Tracker.Observe(claims);
        if (snapshot.ProgressingNonces.Count > 1)
        {
            tracker.AtMostOneSince = null;
            return;
        }

        var now = timeProvider.GetTimestamp();
        tracker.AtMostOneSince ??= now;
        if (timeProvider.GetElapsedTime(tracker.AtMostOneSince.Value, now) >= options.Value.PeerGrace)
        {
            await ClearAsync(alert, cancellationToken).ConfigureAwait(false);
            progressByReplicaId.Remove(replicaId);
        }
    }

    private async Task<IReadOnlyCollection<ReplicaIdClaim>?> ReadClaimsAsync(
        OpenAlertRef alert, string replicaId, IDatabase database, CancellationToken cancellationToken)
    {
        try
        {
            var entries = await database.HashGetAllAsync(ReplicaIdConflictReporter.Key(replicaId))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (entries.Length == 0)
            {
                await ClearAsync(alert, cancellationToken).ConfigureAwait(false);
                progressByReplicaId.Remove(replicaId);
                return null;
            }

            return Parse(entries);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            progressByReplicaId.Remove(replicaId);
            logger.LogWarning(exception, "Replica id conflict reconciliation skipped for {ReplicaId}: claims could not be read.", replicaId);
            return null;
        }
    }

    private async Task ClearAsync(OpenAlertRef alert, CancellationToken cancellationToken)
    {
        try
        {
            await alerts.ClearAsync(alert.Fingerprint, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica id conflict alert {Fingerprint} was not cleared; the retry comes after the peer grace period.", alert.Fingerprint);
        }
    }

    private static ReplicaIdClaim[] Parse(IEnumerable<HashEntry> entries) => entries
        .Where(entry => long.TryParse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        .Select(entry => new ReplicaIdClaim(entry.Name.ToString(),
            long.Parse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture)))
        .ToArray();
}
