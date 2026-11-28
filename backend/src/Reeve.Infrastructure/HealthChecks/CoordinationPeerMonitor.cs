using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class CoordinationPeerMonitor(
    IOwnershipCoordinationMode coordinationMode,
    IClusterStatus status,
    IReplicaIdentity replicaIdentity,
    IOptions<CoordinationOptions> options,
    TimeProvider timeProvider,
    ILogger<CoordinationPeerMonitor> logger) : BackgroundService, ICoordinationPeerStatus
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(5);
    private readonly object _statusLock = new();
    private readonly Dictionary<string, PeerObservation> _peers = new(StringComparer.Ordinal);
    private HealthCheckResult _current = HealthCheckResult.Healthy("No other live replica is present.");
    private DateTimeOffset _nextWarning;
    private bool _membershipUnavailable;

    public HealthCheckResult Current
    {
        get { lock (_statusLock) return _current; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (coordinationMode.IsClustered)
        {
            SetCurrent(HealthCheckResult.Healthy("Ownership coordination is enabled."));
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshOnceAsync(stoppingToken);
            var interval = TimeSpan.FromTicks(options.Value.HeartbeatInterval.Ticks * 6);
            await Task.Delay(interval, timeProvider, stoppingToken);
        }
    }

    public async Task RefreshOnceAsync(CancellationToken cancellationToken = default)
    {
        if (coordinationMode.IsClustered)
        {
            SetCurrent(HealthCheckResult.Healthy("Ownership coordination is enabled."));
            return;
        }

        IReadOnlyList<ClusterMemberStatus> live;
        try
        {
            live = (await ClusterStatusReads.ReadBoundedAsync(status, timeProvider, cancellationToken)).Members
                .Where(ReplicaCounted.IsCounted)
                .ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            lock (_statusLock)
            {
                if (!_membershipUnavailable)
                    logger.LogWarning(exception, "Coordination peer status is unavailable.");
                _membershipUnavailable = true;
            }
            return;
        }

        var now = timeProvider.GetUtcNow();
        var observations = live
            .Where(member => !StringComparer.Ordinal.Equals(member.ReplicaId, replicaIdentity.ReplicaId))
            .ToDictionary(member => member.ReplicaId, StringComparer.Ordinal);
        List<string> sustainedPeers = [];
        lock (_statusLock)
        {
            _membershipUnavailable = false;
            foreach (var previousId in _peers.Keys.Except(observations.Keys, StringComparer.Ordinal).ToArray())
                _peers.Remove(previousId);

            foreach (var (replicaId, member) in observations)
            {
                if (_peers.TryGetValue(replicaId, out var previous)
                    && member.LeaseExpiresAt > previous.LeaseExpiresAt)
                {
                    var liveSince = previous.LiveSince ?? now;
                    if (now - liveSince >= options.Value.PeerGrace)
                        sustainedPeers.Add(replicaId);
                    _peers[replicaId] = new PeerObservation(member.LeaseExpiresAt, liveSince);
                }
                else
                {
                    _peers[replicaId] = new PeerObservation(member.LeaseExpiresAt, null);
                }
            }

            if (sustainedPeers.Count == 0)
            {
                _current = HealthCheckResult.Healthy("No sustained live replica is present.");
                return;
            }

            const string message = "Another live replica has been present while Coordination:Clustered is disabled; enable Coordination:Clustered and restart every replica.";
            _current = HealthCheckResult.Degraded(message);
            if (now >= _nextWarning)
            {
                logger.LogWarning("{CoordinationWarning} Peer ids: {PeerIds}", message, string.Join(",", sustainedPeers));
                _nextWarning = now + WarningInterval;
            }
        }
    }

    private void SetCurrent(HealthCheckResult result)
    {
        lock (_statusLock)
            _current = result;
    }

    private sealed record PeerObservation(DateTimeOffset LeaseExpiresAt, DateTimeOffset? LiveSince);
}
