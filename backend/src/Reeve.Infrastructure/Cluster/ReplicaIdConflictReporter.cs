using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Alerts;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Plugins.Mqtt;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Cluster;

public interface IReplicaIdConflictReporter
{
    Task CheckAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public sealed class ReplicaIdConflictReporter : IReplicaIdConflictReporter
{
    internal static string Key(string replicaId) => $"cluster:replica-id-claim:{replicaId}";

    private readonly IConnectionMultiplexer redis;
    private readonly IReplicaIdentity identity;
    private readonly IAlertRegistry alerts;
    private readonly ISystemClock clock;
    private readonly IOptions<CoordinationOptions> options;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<ReplicaIdConflictReporter> logger;
    private readonly string nonce = Guid.NewGuid().ToString("N");
    private readonly ReplicaIdProgressTracker progress;
    private readonly ReplicaIdClaimPruner pruner;
    private long? lastSuccessfulObservationAt;

    public ReplicaIdConflictReporter(
        IConnectionMultiplexer redis,
        IReplicaIdentity identity,
        IAlertRegistry alerts,
        ISystemClock clock,
        IOptions<CoordinationOptions> options,
        TimeProvider timeProvider,
        ILogger<ReplicaIdConflictReporter> logger)
    {
        this.redis = redis;
        this.identity = identity;
        this.alerts = alerts;
        this.clock = clock;
        this.options = options;
        this.timeProvider = timeProvider;
        this.logger = logger;
        progress = new ReplicaIdProgressTracker(timeProvider, options.Value.PeerGrace);
        pruner = new ReplicaIdClaimPruner(timeProvider);
    }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            var database = redis.GetDatabase();
            var now = clock.UtcNow;
            var peerGrace = options.Value.PeerGrace;
            var key = (RedisKey)Key(identity.ReplicaId);
            var existing = await database.HashGetAllAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false);
            var staleNonces = pruner.FindStale(Parse(existing), nonce, TimeSpan.FromTicks(peerGrace.Ticks * 3))
                .ToHashSet(StringComparer.Ordinal);
            var stale = existing.Where(entry => staleNonces.Contains(entry.Name.ToString())).ToArray();

            var transaction = database.CreateTransaction();
            foreach (var entry in stale)
                transaction.AddCondition(Condition.HashEqual(key, entry.Name, entry.Value));
            _ = transaction.HashSetAsync(key, nonce, now.ToUnixTimeMilliseconds());
            if (stale.Length > 0)
                _ = transaction.HashDeleteAsync(key, stale.Select(entry => entry.Name).ToArray());
            _ = transaction.KeyExpireAsync(key, peerGrace);
            if (!await transaction.ExecuteAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                ResetObservation();
                return;
            }

            var claims = await database.HashGetAllAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false);
            var observationAt = timeProvider.GetTimestamp();
            if (lastSuccessfulObservationAt is { } previous
                && timeProvider.GetElapsedTime(previous, observationAt) > TimeSpan.FromTicks(options.Value.HeartbeatInterval.Ticks * 2))
            {
                progress.Reset();
            }

            lastSuccessfulObservationAt = observationAt;
            var observed = Parse(claims);
            var snapshot = progress.Observe(observed, nonce);
            if (!snapshot.HasSustainedForeignProgress)
                return;

            var kind = AlertKindCatalog.All["cluster.replica_id_conflict"];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["replicaId"] = identity.ReplicaId });
            var message = $"Two processes are using REPLICA_ID={identity.ReplicaId}. Each replica needs a unique id.";
            await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, kind.Severity!.Value,
                new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ResetObservation();
            logger.LogWarning(exception, "Replica id claim check failed; the next check retries.");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await redis.GetDatabase().HashDeleteAsync(Key(identity.ReplicaId), nonce).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Replica id claim cleanup failed during shutdown.");
        }
    }

    private static IReadOnlyCollection<ReplicaIdClaim> Parse(IEnumerable<HashEntry> entries) => entries
        .Where(entry => long.TryParse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        .Select(entry => new ReplicaIdClaim(entry.Name.ToString(),
            long.Parse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture)))
        .ToArray();

    private void ResetObservation()
    {
        progress.Reset();
        lastSuccessfulObservationAt = null;
    }
}
