using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed partial class PoolInstanceReconciler(
    IPoolClientRoster roster,
    IPoolSupervisors supervisors,
    IPoolApplies applies,
    IPoolObserverRegistrations registrations,
    IConfigView<PluginConfig> config,
    PooledProxies proxies,
    IPoolObservationSink applier,
    IPoolLossAlerts lossAlerts,
    PoolEnsureSignal signal,
    PoolViewerCutoff viewers,
    TimeProvider clock,
    ILogger<PoolInstanceReconciler> logger) : BackgroundService
{
    public static readonly TimeSpan EnsureDeadline = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan SettleInterval = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim round = new(1, 1);
    private readonly ConcurrentDictionary<string, IReadOnlyList<Guid>> held = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> reported = new(StringComparer.Ordinal);
    private IReadOnlySet<string> lostPools = new HashSet<string>();

    private bool Settling => proxies.Settling(roster.Connected()).Count > 0 || Released;

    private bool Released => held.Any(entry => entry.Value.Any(instanceId =>
        PoolMoveGate.VerdictOf(entry.Key, proxies.ObservedIn(instanceId), lostPools) == MoveVerdict.Open));

    public Task PassAsync(CancellationToken cancellationToken) => RoundAsync(applies.ApplyAsync, cancellationToken);

    public Task KeepAsync(CancellationToken cancellationToken) => RoundAsync(applies.KeepAsync, cancellationToken);

    private async Task RoundAsync(Func<string, CancellationToken, Task<PoolApplied>> ask, CancellationToken cancellationToken)
    {
        await round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (config.TryGet() is null)
            {
                return;
            }

            lostPools = await RecordLossesAsync(cancellationToken).ConfigureAwait(false);
            var connected = roster.Connected();
            var known = roster.Known();
            var connectedIds = connected.Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal);
            Trim(held, connectedIds);
            Trim(reported, known);
            proxies.Retain(known);
            applier.Retain(known);
            proxies.Reach(connectedIds);
            viewers.Pass(known, connectedIds);
            await Task.WhenAll(connected.Select(pool => ApplyAsync(pool, ask, cancellationToken))).ConfigureAwait(false);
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
            await Task.WhenAll(proxies.Settling(roster.Connected()).Select(pool => ObserveAsync(pool, cancellationToken))).ConfigureAwait(false);
            if (Released)
            {
                signal.Notify();
            }
        }
        finally
        {
            round.Release();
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
        var periodic = false;
        try
        {
            while (true)
            {
                connection ??= roster.NextConnectionAsync(stoppingToken);
                await (settling ? SettleAsync(stoppingToken) : periodic ? KeepAsync(stoppingToken) : PassAsync(stoppingToken)).ConfigureAwait(false);
                tick ??= timer.WaitForNextTickAsync(stoppingToken).AsTask();
                changed ??= signal.WaitAsync(stoppingToken);
                settle ??= Settling ? Task.Delay(SettleInterval, clock, stoppingToken) : null;
                var first = await Task.WhenAny(settle is null ? [tick, changed, connection] : [tick, changed, connection, settle]).ConfigureAwait(false);
                await first.ConfigureAwait(false);
                settling = first == settle;
                periodic = first == tick && !changed.IsCompleted && !connection.IsCompleted;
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

    private async Task ApplyAsync(ConnectedPool pool, Func<string, CancellationToken, Task<PoolApplied>> ask, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await registrations.WhenRegisteredAsync(pool.PoolId, bound.Token).ConfigureAwait(false);
            if (await ask(pool.PoolId, bound.Token).ConfigureAwait(false) is PoolApplied.Observed observed)
            {
                held[pool.PoolId] = observed.Held;
                reported.TryRemove(pool.PoolId, out _);
            }
            else
            {
                Report(pool.PoolId, "not connected", () => LogNotConnected(logger, pool.PoolId));
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            Report(pool.PoolId, $"{exception.GetType().Name}: {exception.Message}", () => LogNotApplied(logger, exception, pool.PoolId));
        }
    }

    private async Task ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var observed = await supervisors.ObserveAsync(pool, bound.Token).ConfigureAwait(false);
            proxies.Apply(pool.PoolId, observed);
            applier.Apply(pool.PoolId, observed);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogNotObserved(logger, exception, pool.PoolId);
        }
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

    private static void Trim<T>(ConcurrentDictionary<string, T> memory, IReadOnlySet<string> kept)
    {
        foreach (var poolId in memory.Keys.Where(poolId => !kept.Contains(poolId)))
        {
            memory.TryRemove(poolId, out _);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The open pool alerts could not be read; the instances of an unreachable pool keep their recorded state until the next pass.")]
    private static partial void LogLossesUnread(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The desired set of the pool {PoolId} could not be applied; the next pass tries again.")]
    private static partial void LogNotApplied(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The desired set of the pool {PoolId} was not applied, because the replica that was asked is not connected to the pool; the next pass tries again.")]
    private static partial void LogNotConnected(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The supervisor of the pool {PoolId} could not be observed while one of its instances was starting or stopping; the next pass reads it again.")]
    private static partial void LogNotObserved(ILogger logger, Exception exception, string poolId);
}
