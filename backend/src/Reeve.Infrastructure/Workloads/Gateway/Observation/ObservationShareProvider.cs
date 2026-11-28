using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationShareReport(long ShareBytes, long TotalBytes, long Instances,
    long MinShareBytes, string Knob, long KnobBytesForMinShare)
{
    public bool BelowMinimum => ShareBytes < MinShareBytes;
}

internal sealed class ObservationShareProvider
{
    private readonly Func<CancellationToken, Task<long>> _countInstances;
    private readonly IClusterStatus? _status;
    private readonly IReplicaIdentity? _identity;
    private readonly bool _useMembership;
    private readonly WorkloadObservationReplicationOptions _options;
    private long _replicas = 1;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger<ObservationShareProvider> _logger;
    private readonly Lock _lock = new();
    private long _instances = 1;
    private long? _countedAt;
    private bool _counting;
    private bool _refreshFailed;
    private Task _refresh = Task.CompletedTask;
    private readonly CancellationToken _shutdown;

    public ObservationShareProvider(RedisObservationStore store, IClusterStatus status,
        IReplicaIdentity identity, IObservationReplicationMode replicationMode,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time, ObservationMetrics metrics, ILogger<ObservationShareProvider> logger,
        CancellationToken shutdown = default)
        : this(ct => store.CountInstancesAsync(ct), status, identity, replicationMode,
            options, time, metrics, logger, shutdown)
    {
    }

    internal ObservationShareProvider(Func<CancellationToken, Task<long>> countInstances,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time, ObservationMetrics metrics, ILogger<ObservationShareProvider> logger)
        : this(countInstances, options, time, metrics, logger, null, null, false, default)
    {
    }

    internal ObservationShareProvider(Func<CancellationToken, Task<long>> countInstances, IClusterStatus status,
        IReplicaIdentity identity,
        IObservationReplicationMode replicationMode,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time, ObservationMetrics metrics, ILogger<ObservationShareProvider> logger,
        CancellationToken shutdown = default)
        : this(countInstances, options, time, metrics, logger, status, identity, replicationMode.Enabled, shutdown)
    {
    }

    private ObservationShareProvider(Func<CancellationToken, Task<long>> countInstances,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time, ObservationMetrics metrics, ILogger<ObservationShareProvider> logger,
        IClusterStatus? status, IReplicaIdentity? identity, bool useMembership,
        CancellationToken shutdown)
    {
        ArgumentNullException.ThrowIfNull(options);
        _countInstances = countInstances;
        _status = status;
        _identity = identity;
        _useMembership = useMembership;
        _shutdown = shutdown;
        _options = options.Value;
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    public ObservationShareReport Report
    {
        get
        {
            long instances;
            int replicas;
            lock (_lock) { instances = _instances; replicas = (int)_replicas; }
            var total = ObservationBudget.Total(_options, replicas);
            var (knob, needed) = ObservationBudget.KnobForMinShare(_options, instances, replicas);
            return new ObservationShareReport(Share(instances, replicas), total, instances, _options.MinShareBytes, knob, needed);
        }
    }

    public ValueTask<long> GetShareAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long share;
        var startRefresh = false;
        lock (_lock)
        {
            if (!_counting && (_countedAt is not { } at
                || _time.GetElapsedTime(at).TotalSeconds >= _options.InstanceCountCacheSeconds))
            {
                _counting = true;
                startRefresh = true;
            }
            share = Share(_instances, (int)_replicas);
            if (startRefresh) _refresh = Task.Run(RefreshInBackgroundAsync, CancellationToken.None);
        }

        return ValueTask.FromResult(share);
    }

    internal Task RefreshCompletion
    {
        get { lock (_lock) return _refresh; }
    }

    private async Task RefreshInBackgroundAsync()
    {
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(_options.InstanceCountRefreshTimeoutMilliseconds), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _shutdown);
        try { await RefreshCoreAsync(linked.Token, _shutdown).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    internal Task RefreshAsync(CancellationToken ct)
    {
        lock (_lock) _counting = true;
        return RefreshCoreAsync(ct, ct);
    }

    private async Task RefreshCoreAsync(CancellationToken ct, CancellationToken abandon)
    {
        var failed = false;
        Exception? failureCause = null;
        try
        {
            try
            {
                var instances = Math.Max(1, await _countInstances(ct).ConfigureAwait(false));
                lock (_lock)
                {
                    _instances = instances;
                }
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed = true;
                failureCause = ex;
            }

            if (_useMembership)
            {
                try
                {
                    var read = await _status!.ReadAsync(ct).ConfigureAwait(false);
                    var live = read.Members.Where(member => member.LeaseValid && member.State == "active").ToList();
                    var count = live.Any(member => StringComparer.Ordinal.Equals(member.ReplicaId, _identity!.ReplicaId))
                        ? live.Count : live.Count + 1;
                    lock (_lock) _replicas = Math.Max(1, count);
                }
                catch (OperationCanceledException) when (abandon.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed = true;
                    failureCause ??= ex;
                }
            }

            lock (_lock)
            {
                _countedAt = _time.GetTimestamp();
                if (failed && !_refreshFailed)
                    _logger.LogWarning(failureCause, "Observation share refresh failed; retaining the last successful values");
                else if (!failed && _refreshFailed)
                    _logger.LogInformation("Observation share refresh recovered");
                _refreshFailed = failed;
            }
            Publish();
        }
        finally
        {
            lock (_lock) _counting = false;
        }
    }

    private void Publish()
    {
        var report = Report;
        _metrics.Budget(report.BelowMinimum, report.Knob, report.KnobBytesForMinShare);
    }

    private long Share(long instances, int replicas) =>
        ObservationBudget.Share(_options, ObservationBudget.Total(_options, replicas), instances);
}
