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
    PoolEnsureSignal signal,
    PoolBackoffResets resets,
    IReplicaPhase phase,
    ISafeModeState safeMode,
    TimeProvider clock,
    ILogger<PoolInstanceReconciler> logger) : BackgroundService
{
    public static readonly TimeSpan EnsureDeadline = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan OperateDeadline = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim round = new(1, 1);

    [SingleNodeState("What this process last said about each pool it stayed silent for or could not reach, so that a repeated reason is logged once. A peer replica keeps its own, and a restarted process logs again.")]
    private readonly ConcurrentDictionary<string, string> reported = new(StringComparer.Ordinal);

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

            var inputs = DesiredInputs.Of(generation);
            var resetting = resets.Take();
            proxies.Retain(roster.Known());
            await Task.WhenAll(roster.Connected().Select(pool => ReconcileAsync(pool, inputs, resetting, cancellationToken))).ConfigureAwait(false);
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
        try
        {
            while (true)
            {
                var connection = roster.NextConnectionAsync(stoppingToken);
                await PassAsync(stoppingToken).ConfigureAwait(false);
                tick ??= timer.WaitForNextTickAsync(stoppingToken).AsTask();
                changed ??= signal.WaitAsync(stoppingToken);
                var first = await Task.WhenAny(tick, changed, connection).ConfigureAwait(false);
                if (first == tick)
                {
                    tick = null;
                }
                else if (first == changed)
                {
                    changed = null;
                }

                await first.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ReconcileAsync(ConnectedPool pool, DesiredInputs inputs, bool resetting, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await registrations.WhenRegisteredAsync(pool.PoolId, bound.Token).ConfigureAwait(false);
            switch (await PoolDesiredSets.BuildAsync(pool.PoolId, inputs, builds, bound.Token).ConfigureAwait(false))
            {
                case PoolDesired.Silent silent:
                    Report(pool.PoolId, $"silent: {silent.Reason}", () => LogSilent(logger, pool.PoolId, silent.Reason));
                    break;
                case PoolDesired.Ready ready:
                    reported.TryRemove(pool.PoolId, out _);
                    await EnsureAsync(pool, ready.Set, resetting, bound.Token, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("The desired set of a pool is not a known case.");
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            Report(pool.PoolId, $"failed: {exception.GetType().Name}: {exception.Message}", () => LogNotEnsured(logger, exception, pool.PoolId));
        }
    }

    private async Task EnsureAsync(ConnectedPool pool, DesiredInstances desired, bool resetting, CancellationToken bound, CancellationToken cancellationToken)
    {
        var observed = await supervisors.EnsureAsync(pool, desired, bound).ConfigureAwait(false);
        proxies.Apply(pool.PoolId, observed);
        applier.Apply(observed);
        if (resetting)
        {
            await ResetAsync(pool, observed, desired.Generation, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ResetAsync(ConnectedPool pool, PoolObserved observed, long generation, CancellationToken cancellationToken)
    {
        var failed = observed.Instances.Where(instance => instance.State is InstanceState.Failed).Select(instance => instance.InstanceId).ToList();
        await Task.WhenAll(failed.Select(instanceId => RestartAsync(pool, instanceId, generation, cancellationToken))).ConfigureAwait(false);
    }

    private async Task RestartAsync(ConnectedPool pool, Guid instanceId, long generation, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(OperateDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var answer = await supervisors.OperateAsync(pool, instanceId, new InstanceOperation.Start(), generation, bound.Token).ConfigureAwait(false);
            if (answer is OperatorAnswer.Stale stale)
            {
                await supervisors.OperateAsync(pool, instanceId, new InstanceOperation.Start(), stale.HeldGeneration, bound.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogNotRestarted(logger, exception, instanceId);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica sends no desired set to the pool {PoolId}: {Reason}.")]
    private static partial void LogSilent(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor of the pool {PoolId} could not be ensured; the next pass tries again.")]
    private static partial void LogNotEnsured(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The start of the failed plugin instance {InstanceId} could not be requested after the grants converged.")]
    private static partial void LogNotRestarted(ILogger logger, Exception exception, Guid instanceId);
}

internal sealed class PoolBackoffResets
{
    private int pending;

    public void Request() => Volatile.Write(ref pending, 1);

    public bool Take() => Interlocked.Exchange(ref pending, 0) == 1;
}
