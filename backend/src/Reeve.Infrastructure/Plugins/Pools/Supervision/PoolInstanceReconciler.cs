using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed partial class PoolInstanceReconciler(
    IPoolClientRoster roster,
    IPoolSupervisors supervisors,
    IPoolObserverRegistrations registrations,
    IPooledTypeBuilds builds,
    IClusterGenerations generations,
    PooledProxies proxies,
    IPoolObservationSink applier,
    IPoolLossAlerts lossAlerts,
    PoolEnsureSignal signal,
    PoolBackoffResets resets,
    IPoolBindingReaper reaper,
    IPoolHomes homes,
    IPoolOperations operations,
    IReplicaPhase phase,
    ISafeModeState safeMode,
    TimeProvider clock,
    ILogger<PoolInstanceReconciler> logger) : BackgroundService
{
    public static readonly TimeSpan EnsureDeadline = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan OperateDeadline = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan SettleInterval = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim round = new(1, 1);
    private readonly Lock reloadGate = new();
    private Task reloads = Task.CompletedTask;
    private IReadOnlySet<string> lostPools = new HashSet<string>();
    private readonly ConcurrentDictionary<Guid, string> held = new();

    [SingleNodeState("What this process last said about each pool it stayed silent for or could not reach, so that a repeated reason is logged once. A peer replica keeps its own, and a restarted process logs again.")]
    private readonly ConcurrentDictionary<string, string> reported = new(StringComparer.Ordinal);

    [SingleNodeState("The desired set this process last sent each pool, so that a set it sends again unchanged is not logged again. A peer replica keeps its own, and a restarted process logs again.")]
    private readonly ConcurrentDictionary<string, DesiredInstances> sent = new(StringComparer.Ordinal);

    public async Task PassAsync(CancellationToken cancellationToken)
    {
        await round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var generation = PoolClientDemand.Serves(phase.Current, safeMode.IsActive) ? generations.Current : null;
            if (generation is null)
            {
                return;
            }

            lostPools = await RecordLossesAsync(cancellationToken).ConfigureAwait(false);
            var inputs = DesiredInputs.Of(generation);
            var requested = resets.Requested;
            var connected = roster.Connected();
            var known = roster.Known();
            Trim(sent, known);
            Trim(reported, known);
            proxies.Retain(known);
            applier.Retain(known);
            var connectedIds = connected.Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal);
            proxies.Reach(connectedIds);
            var reload = await reaper.PassAsync(known, connectedIds, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(connected.Select(pool => ReconcileAndSpendAsync(pool, inputs, requested, cancellationToken))).ConfigureAwait(false);
            Reload(reload, cancellationToken);
        }
        finally
        {
            round.Release();
        }
    }

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        await round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!PoolClientDemand.Serves(phase.Current, safeMode.IsActive) || generations.Current is null)
            {
                return;
            }

            await Task.WhenAll(proxies.Settling(roster.Connected()).Select(pool => ObserveAsync(pool, cancellationToken))).ConfigureAwait(false);
            if (held.Any(entry => PoolMoveGate.VerdictOf(entry.Value, proxies.ObservedIn(entry.Key), lostPools) == MoveVerdict.Open))
            {
                signal.Notify();
            }
        }
        finally
        {
            round.Release();
        }
    }

    internal Task WhenReloadedAsync() => Volatile.Read(ref reloads);

    private async Task ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await ObservedAsync(pool, await supervisors.ObserveAsync(pool, bound.Token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogNotObserved(logger, exception, pool.PoolId);
        }
    }

    private void Reload(IReadOnlyList<ReapedInstance> instances, CancellationToken cancellationToken)
    {
        if (instances.Count == 0)
        {
            return;
        }

        var started = Task.Run(() => Task.WhenAll(instances.Select(instance => ReloadAsync(instance, cancellationToken))), CancellationToken.None);
        lock (reloadGate)
        {
            reloads = Task.WhenAll(reloads, started);
        }
    }

    private async Task ReloadAsync(ReapedInstance reaped, CancellationToken cancellationToken)
    {
        if (!StillInItsPool(reaped) || (reaped.Incarnation is { } before && proxies.StateOf(reaped.InstanceId) is InstanceState.Running running && running.Incarnation != before))
        {
            return;
        }

        try
        {
            var answer = await operations.OperateAsync(reaped.InstanceId, PoolOperationKind.Reload, cancellationToken).ConfigureAwait(false);
            if (!IsTransient(answer))
            {
                return;
            }

            PutBackWhileInItsPool(reaped);
            LogNotReloaded(logger, reaped.InstanceId, answer.GetType().Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PutBackWhileInItsPool(reaped);
            LogNotReloadedFailed(logger, exception, reaped.InstanceId);
        }
    }

    private static bool IsTransient(PoolOperation answer) => answer switch
    {
        PoolOperation.Unreachable or PoolOperation.Unconfirmed => true,
        PoolOperation.Refused { Code: PoolOperations.Stale } => true,
        _ => false,
    };

    private void PutBackWhileInItsPool(ReapedInstance reaped)
    {
        if (StillInItsPool(reaped))
        {
            reaper.PutBack(reaped);
        }
    }

    private bool StillInItsPool(ReapedInstance reaped)
    {
        if (generations.Current is not { } generation)
        {
            return true;
        }

        var inputs = DesiredInputs.Of(generation);
        return inputs.Instances.Rows.TryGetValue(reaped.InstanceId, out var row)
            && string.Equals(inputs.Assignments.TryPoolOf(row.PluginTypeId), reaped.PoolId, StringComparison.Ordinal);
    }

    private async Task<IReadOnlySet<string>> RecordLossesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var lost = await lossAlerts.OpenAsync(cancellationToken).ConfigureAwait(false);
            applier.Lose(lost);
            return lost;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogLossesUnread(logger, exception);
            return lostPools;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SupervisorTimings.EnsureInterval, clock);
        Task<bool>? tick = null;
        Task? changed = null;
        Task? connection = null;
        Task? settle = null;
        var settling = false;
        try
        {
            while (true)
            {
                connection ??= roster.NextConnectionAsync(stoppingToken);
                await (settling ? SettleAsync(stoppingToken) : PassAsync(stoppingToken)).ConfigureAwait(false);
                tick ??= timer.WaitForNextTickAsync(stoppingToken).AsTask();
                changed ??= signal.WaitAsync(stoppingToken);
                settle ??= proxies.Settling(roster.Connected()).Count > 0 ? Task.Delay(SettleInterval, clock, stoppingToken) : null;
                var first = await Task.WhenAny(settle is null ? [tick, changed, connection] : [tick, changed, connection, settle]).ConfigureAwait(false);
                await first.ConfigureAwait(false);
                settling = first == settle;
                if (settling)
                {
                    settle = null;
                }
                else if (first == tick)
                {
                    tick = null;
                }
                else if (first == changed)
                {
                    changed = null;
                }
                else
                {
                    connection = null;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ReconcileAndSpendAsync(ConnectedPool pool, DesiredInputs inputs, long requested, CancellationToken cancellationToken)
    {
        if (await ReconcileAsync(pool, inputs, resets.Pending(pool.PoolId, requested), cancellationToken).ConfigureAwait(false))
        {
            resets.Spend(pool.PoolId, requested);
        }
    }

    private async Task<bool> ReconcileAsync(ConnectedPool pool, DesiredInputs inputs, bool resetting, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await registrations.WhenRegisteredAsync(pool.PoolId, bound.Token).ConfigureAwait(false);
            switch (await PoolDesiredSets.BuildAsync(pool.PoolId, inputs, builds, bound.Token).ConfigureAwait(false))
            {
                case PoolDesired.Silent silent:
                    sent.TryRemove(pool.PoolId, out _);
                    Report(pool.PoolId, $"silent: {silent.Reason}", () => LogSilent(logger, pool.PoolId, silent.Reason));
                    await ObservedAsync(pool, await supervisors.ObserveAsync(pool, bound.Token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                    return false;
                case PoolDesired.Ready ready:
                    reported.TryRemove(pool.PoolId, out _);
                    try
                    {
                        return await EnsureAsync(pool, Gated(pool.PoolId, ready.Set), resetting, bound.Token, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        applier.Refuse(pool.PoolId, ready.Refused);
                    }
                default:
                    throw new InvalidOperationException("The desired set of a pool is not a known case.");
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            Report(pool.PoolId, $"failed: {exception.GetType().Name}: {exception.Message}", () => LogNotEnsured(logger, exception, pool.PoolId));
            return false;
        }
    }

    private DesiredInstances Gated(string poolId, DesiredInstances set)
    {
        var holding = PoolMoveGate.Held(poolId, set.Instances.Select(instance => instance.InstanceId), proxies.ObservedIn, lostPools);
        foreach (var entry in held.Where(entry => entry.Value == poolId && !holding.Contains(entry.Key)).ToList())
        {
            held.TryRemove(entry);
        }

        foreach (var instanceId in holding)
        {
            held[instanceId] = poolId;
        }

        return holding.Count == 0 ? set : set with { Instances = [.. set.Instances.Where(instance => !holding.Contains(instance.InstanceId))] };
    }

    private async Task<bool> EnsureAsync(ConnectedPool pool, DesiredInstances desired, bool resetting, CancellationToken bound, CancellationToken cancellationToken)
    {
        if (!sent.TryGetValue(pool.PoolId, out var previous) || !Same(previous, desired))
        {
            sent[pool.PoolId] = desired;
            LogEnsured(logger, pool.PoolId, desired.Generation, desired.Instances.Count);
        }

        var observed = await supervisors.EnsureAsync(pool, desired, bound).ConfigureAwait(false);
        await ObservedAsync(pool, observed, cancellationToken).ConfigureAwait(false);
        return !resetting || await ResetAsync(pool, observed, desired.Generation, cancellationToken).ConfigureAwait(false);
    }

    private static void Trim<T>(ConcurrentDictionary<string, T> memory, IReadOnlySet<string> known)
    {
        foreach (var poolId in memory.Keys.Where(poolId => !known.Contains(poolId)))
        {
            memory.TryRemove(poolId, out _);
        }
    }

    private static bool Same(DesiredInstances previous, DesiredInstances desired) =>
        previous.Generation == desired.Generation && previous.Instances.SequenceEqual(desired.Instances);

    private async Task ObservedAsync(ConnectedPool pool, PoolObserved observed, CancellationToken cancellationToken)
    {
        proxies.Apply(pool.PoolId, observed);
        applier.Apply(pool.PoolId, observed);
        var roster = reaper.NeedsRoster(observed) ? await homes.RosterAsync(pool, cancellationToken).ConfigureAwait(false) : HomeRoster.Unknown;
        Reload(reaper.Orphaned(pool.PoolId, roster, observed), cancellationToken);
    }

    private async Task<bool> ResetAsync(ConnectedPool pool, PoolObserved observed, long generation, CancellationToken cancellationToken)
    {
        var failed = observed.Instances.Where(instance => instance.State is InstanceState.Failed).Select(instance => instance.InstanceId).ToList();
        var results = await Task.WhenAll(failed.Select(instanceId => RestartAsync(pool, instanceId, generation, cancellationToken))).ConfigureAwait(false);
        return results.All(done => done);
    }

    private async Task<bool> RestartAsync(ConnectedPool pool, Guid instanceId, long generation, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(OperateDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var answer = await supervisors.OperateAsync(pool, instanceId, new InstanceOperation.Start(), generation, bound.Token).ConfigureAwait(false);
            if (answer is OperatorAnswer.Stale && generations.Current is { } current)
            {
                await supervisors.OperateAsync(pool, instanceId, new InstanceOperation.Start(), current.Head, bound.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogNotRestarted(logger, exception, instanceId);
            return false;
        }
    }

    private void Report(string poolId, string reason, Action log)
    {
        if (!reported.TryGetValue(poolId, out var previous) || previous != reason)
        {
            reported[poolId] = reason;
            log();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin instance {InstanceId} was not reloaded for fresh bindings after its pool returned ({Answer}); the next pass tries again.")]
    private static partial void LogNotReloaded(ILogger logger, Guid instanceId, string answer);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin instance {InstanceId} could not be reloaded for fresh bindings after its pool returned; the next pass tries again.")]
    private static partial void LogNotReloadedFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The open pool alerts could not be read; the instances of an unreachable pool keep their recorded state until the next pass.")]
    private static partial void LogLossesUnread(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica sends the pool {PoolId} the desired set of generation {Generation} with {Instances} instance(s).")]
    private static partial void LogEnsured(ILogger logger, string poolId, long generation, int instances);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica sends no desired set to the pool {PoolId}: {Reason}.")]
    private static partial void LogSilent(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor of the pool {PoolId} could not be ensured; the next pass tries again.")]
    private static partial void LogNotEnsured(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The supervisor of the pool {PoolId} could not be observed while one of its instances was starting or stopping; the next pass reads it again.")]
    private static partial void LogNotObserved(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The start of the failed plugin instance {InstanceId} could not be requested after the grants converged.")]
    private static partial void LogNotRestarted(ILogger logger, Exception exception, Guid instanceId);
}

internal sealed class PoolBackoffResets
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, long> spent = new(StringComparer.Ordinal);
    private long requested;

    public long Requested => Volatile.Read(ref requested);

    public void Request() => Interlocked.Increment(ref requested);

    public bool Pending(string poolId, long through)
    {
        lock (gate)
        {
            return through > spent.GetValueOrDefault(poolId);
        }
    }

    public void Spend(string poolId, long through)
    {
        lock (gate)
        {
            spent[poolId] = Math.Max(spent.GetValueOrDefault(poolId), through);
        }
    }
}
