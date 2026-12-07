using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed partial class ObservationSweeper
{
    public static readonly TimeSpan AliveTtl = TimeSpan.FromSeconds(120);

    public const string NotReplicatingSource = "not_replicating";
    public const string AliveLostSource = "alive_lost";

    private const int NearShareFraction = 16;

    public const int MaxOrphansPerPass = 64;

    private readonly IObservationReplicationMode _replicationMode;
    private readonly RedisObservationStore _store;
    private readonly ObservationShareProvider _shares;
    private readonly ObservationPresence _presence;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly TimeSpan _notReplicatingAfter;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger<ObservationSweeper> _logger;
    private readonly Dictionary<Guid, Mismatch> _mismatches = [];
    private readonly HashSet<Guid> _aliveLostPending = [];

    private long _sweeps;
    private long _taints;
    private long _aliveLostTaints;
    private long _forgotten;
    private long _orphansForgotten;
    private long _reconciled;
    private long _removed;
    private long _trimmed;
    private long _failures;

    public ObservationSweeper(
        IObservationReplicationMode replicationMode,
        RedisObservationStore store,
        ObservationShareProvider shares,
        IWorkloadSessionRegistry sessions,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILogger<ObservationSweeper> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _replicationMode = replicationMode;
        _store = store;
        _shares = shares;
        _presence = new ObservationPresence(sessions, time);
        _options = options.Value;
        _notReplicatingAfter = _options.NotReplicatingAfter;
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    internal IObservationReplicationMode ReplicationMode => _replicationMode;

    internal long Sweeps => Interlocked.Read(ref _sweeps);

    internal long Taints => Interlocked.Read(ref _taints);

    internal long AliveLostTaints => Interlocked.Read(ref _aliveLostTaints);

    internal long Forgotten => Interlocked.Read(ref _forgotten);

    internal long OrphansForgotten => Interlocked.Read(ref _orphansForgotten);

    internal long Reconciled => Interlocked.Read(ref _reconciled);

    internal long Removed => Interlocked.Read(ref _removed);

    internal long Trimmed => Interlocked.Read(ref _trimmed);

    internal long Failures => Interlocked.Read(ref _failures);

    public async Task SweepAsync(CancellationToken ct)
    {
        if (!_replicationMode.Enabled) return;
        await CheckAliveAsync(ct).ConfigureAwait(false);
        var scan = await ScanAsync(ct).ConfigureAwait(false);
        if (scan is null) return;
        var scanned = scan.Instances;
        var members = await ReadMembersAsync(ct).ConfigureAwait(false);
        if (members is null) return;

        await ReconcileAsync(scan, members, ct).ConfigureAwait(false);
        await TrimAsync(scanned, ct).ConfigureAwait(false);
        await ForgetDormantAsync(scanned, members, ct).ConfigureAwait(false);
        await ForgetOrphansAsync(scan.Orphans, ct).ConfigureAwait(false);
        await TaintNotReplicatingAsync(scanned, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _sweeps);
    }

    internal async Task<bool> ForgetDormantAsync(Guid instanceId, bool wasMember, CancellationToken ct)
    {
        if (wasMember) await _store.RemoveInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var forgotten = false;
        try
        {
            forgotten = await _store.ForgetAsync(instanceId, _options.DormantAfter, ct).ConfigureAwait(false);
        }
        finally
        {
            if (wasMember && !forgotten)
                await _store.RegisterInstanceAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
        }

        if (forgotten) Interlocked.Increment(ref _forgotten);
        return forgotten;
    }

    private async Task CheckAliveAsync(CancellationToken ct)
    {
        bool present;
        try
        {
            present = await _store.ExtendAliveAsync(AliveTtl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("extending the observation liveness key", ex);
            return;
        }

        if (present)
        {
            await RetryAliveLostTaintsAsync(ct).ConfigureAwait(false);
            return;
        }

        var members = await ReadMembersAsync(ct).ConfigureAwait(false);
        if (members is null) return;
        _logger.LogWarning("No host refreshed the observation liveness key within {Ttl}; marking {Count} chains as broken.",
            AliveTtl, members.Count);
        _aliveLostPending.UnionWith(members);
        await RetryAliveLostTaintsAsync(ct).ConfigureAwait(false);
        try
        {
            await _store.CreateAliveAsync(AliveTtl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("creating the observation liveness key", ex);
        }
    }

    private async Task RetryAliveLostTaintsAsync(CancellationToken ct)
    {
        foreach (var instanceId in _aliveLostPending.ToList())
        {
            try
            {
                if (await _store.TaintAsync(instanceId, null, ct).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref _aliveLostTaints);
                    _metrics.Taint(AliveLostSource);
                }

                _aliveLostPending.Remove(instanceId);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"marking the chain of workload instance {instanceId} after a gap in the feature", ex);
            }
        }
    }

    private async Task<ObservationCursorScan?> ScanAsync(CancellationToken ct)
    {
        try
        {
            return await _store.ScanCursorsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("scanning observation cursors", ex);
            return null;
        }
    }

    private async Task<HashSet<Guid>?> ReadMembersAsync(CancellationToken ct)
    {
        try
        {
            return [.. await _store.ReadInstanceSetAsync(ct).ConfigureAwait(false)];
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("reading the observation instance set", ex);
            return null;
        }
    }

    internal async Task ReconcileAsync(ObservationCursorScan scan, HashSet<Guid> members, CancellationToken ct)
    {
        foreach (var instance in scan.Instances)
        {
            if (instance.Opt == ObservationOptIn.OffOpt || instance.Session == Guid.Empty
                || !members.Add(instance.InstanceId)) continue;
            try
            {
                await _store.RegisterInstanceAsync(instance.InstanceId, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _reconciled);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                members.Remove(instance.InstanceId);
                Failed($"adding workload instance {instance.InstanceId} to the observation instance set", ex);
            }
        }

        var cursors = scan.Instances.Select(s => s.InstanceId).ToHashSet();
        var candidates = members.Where(m => !cursors.Contains(m)).ToList();
        if (candidates.Count == 0) return;
        if (!scan.Complete || cursors.Count == 0)
        {
            LogScanKeepingMembers(_logger, scan.Complete ? "empty" : "partial", candidates.Count);
            return;
        }

        IReadOnlySet<Guid> gone;
        try
        {
            gone = await _store.WithoutCursorAsync(candidates, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("checking the cursors of observation instances the scan did not find", ex);
            return;
        }

        foreach (var member in candidates.Where(gone.Contains))
        {
            try
            {
                await _store.RemoveInstanceAsync(member, ct).ConfigureAwait(false);
                members.Remove(member);
                Interlocked.Increment(ref _removed);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"removing workload instance {member} from the observation instance set", ex);
            }
        }
    }

    private async Task TrimAsync(IReadOnlyList<ObservationInstanceScan> scanned, CancellationToken ct)
    {
        long share;
        IReadOnlyDictionary<Guid, long?> measured;
        var holding = scanned.Where(s => s.Session != Guid.Empty).ToList();
        try
        {
            share = await _shares.GetShareAsync(ct).ConfigureAwait(false);
            measured = await _store.ReadMeasuredAsync([.. holding.Select(s => s.InstanceId)], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("reading the observation share and measurements", ex);
            return;
        }

        var near = share - share / NearShareFraction;
        foreach (var scan in holding)
        {
            var bytes = measured.GetValueOrDefault(scan.InstanceId);
            if (bytes is { } b ? b < near : scan.Opt == ObservationOptIn.OffOpt) continue;
            try
            {
                await _store.TrimAsync(scan.InstanceId, share, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _trimmed);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"trimming the observations of workload instance {scan.InstanceId}", ex);
            }
        }
    }

    private async Task ForgetDormantAsync(IReadOnlyList<ObservationInstanceScan> scanned, HashSet<Guid> members,
        CancellationToken ct)
    {
        DateTimeOffset redisNow;
        try
        {
            redisNow = (await _store.ReadCursorsAsync([], ct).ConfigureAwait(false)).RedisTime;
        }
        catch (Exception ex) when (Survivable(ex, ct))
        {
            Failed("reading the Redis clock", ex);
            return;
        }

        var dormantBefore = redisNow - _options.DormantAfter;
        foreach (var scan in scanned)
        {
            var since = scan.Session == Guid.Empty ? scan.ReservedAt : scan.Closed ? scan.ClosedAt : null;
            if (since is not { } at || at > dormantBefore) continue;
            try
            {
                if (await ForgetDormantAsync(scan.InstanceId, members.Contains(scan.InstanceId), ct).ConfigureAwait(false))
                    members.Remove(scan.InstanceId);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"forgetting dormant workload instance {scan.InstanceId}", ex);
            }
        }
    }

    private async Task ForgetOrphansAsync(IReadOnlyList<Guid> orphans, CancellationToken ct)
    {
        foreach (var instanceId in orphans.Take(MaxOrphansPerPass))
        {
            try
            {
                if (await _store.ForgetAsync(instanceId, _options.DormantAfter, ct).ConfigureAwait(false))
                    Interlocked.Increment(ref _orphansForgotten);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"forgetting the orphaned observation keys of workload instance {instanceId}", ex);
            }
        }
    }

    private async Task TaintNotReplicatingAsync(IReadOnlyList<ObservationInstanceScan> scanned, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var mismatched = new HashSet<Guid>();
        foreach (var scan in scanned)
        {
            try
            {
                var presence = await _presence.GetAsync(scan.InstanceId, ct).ConfigureAwait(false);
                if (presence is null || presence.SessionId == scan.Session) continue;
                mismatched.Add(scan.InstanceId);
                await TaintIfStaleAsync(scan.InstanceId, presence.SessionId, now, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (Survivable(ex, ct))
            {
                Failed($"marking the chain of workload instance {scan.InstanceId} against its presence", ex);
            }
        }

        foreach (var instanceId in _mismatches.Keys.Where(id => !mismatched.Contains(id)).ToList())
            _mismatches.Remove(instanceId);
    }

    private async Task TaintIfStaleAsync(Guid instanceId, Guid session, DateTimeOffset now, CancellationToken ct)
    {
        if (!_mismatches.TryGetValue(instanceId, out var mismatch) || mismatch.Session != session)
            mismatch = new Mismatch(session, now, false);
        if (!mismatch.Tainted && now - mismatch.Since >= _notReplicatingAfter)
        {
            mismatch = mismatch with { Tainted = true };
            _logger.LogWarning("Workload instance {InstanceId} has held session {SessionId} without opening an observation " +
                               "chain; marking the chain as broken.", instanceId, session);
            if (await _store.TaintAsync(instanceId, session, ct).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _taints);
                _metrics.Taint(NotReplicatingSource);
            }
        }

        _mismatches[instanceId] = mismatch;
    }

    private static bool Survivable(Exception ex, CancellationToken ct) =>
        ex is not OperationCanceledException || !ct.IsCancellationRequested;

    private void Failed(string what, Exception ex)
    {
        Interlocked.Increment(ref _failures);
        _logger.LogWarning(ex, "The observation sweep carried on after {What} failed.", what);
    }

    private readonly record struct Mismatch(Guid Session, DateTimeOffset Since, bool Tainted);

    [LoggerMessage(Level = LogLevel.Information, Message = "The observation scan was {Kind}; keeping {Count} members it found no cursor for.")]
    private static partial void LogScanKeepingMembers(ILogger logger, string kind, int count);
}
