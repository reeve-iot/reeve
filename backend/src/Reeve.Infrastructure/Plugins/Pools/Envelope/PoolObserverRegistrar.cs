using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal interface IPoolObserverRegistrations
{
    Task WhenRegisteredAsync(string poolId, CancellationToken cancellationToken);

    Task RegisterNowAsync(CancellationToken cancellationToken);
}

internal interface IPoolReregistrations
{
    Task<bool> ReregisterAsync(string poolId, CancellationToken cancellationToken);
}

internal sealed partial class PoolObserverRegistrar(
    IPoolClientRoster roster,
    IPoolClientRemovals removals,
    PoolHostObservers observers,
    IReplicaIdentity replica,
    ReplicaProcessIdentity process,
    AutomationTriggerReloader triggerReloader,
    Func<(string Host, int Port)?> egressEndpoint,
    IReplicaPhase phase,
    IBackendReplicas replicas,
    TimeProvider clock,
    ILogger<PoolObserverRegistrar> logger) : BackgroundService, IPoolObserverRegistrations, IPoolReregistrations
{
    public static readonly TimeSpan UnregisterDeadline = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(1);

    private readonly Channel<string> departed = Channel.CreateUnbounded<string>();

    private readonly SemaphoreSlim round = new(1, 1);

    private readonly Lock seenGate = new();

    private readonly ConcurrentDictionary<string, Published> published = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, TaskCompletionSource> registered = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, DateTimeOffset?> registeredOver = new(StringComparer.Ordinal);

    private HashSet<string> seenActive = new(StringComparer.Ordinal);

    public Task WhenRegisteredAsync(string poolId, CancellationToken cancellationToken) =>
        SignalOf(poolId).Task.WaitAsync(cancellationToken);

    private TaskCompletionSource SignalOf(string poolId)
    {
        var signal = registered.GetOrAdd(poolId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!signal.Task.IsCompletedSuccessfully || registeredOver.GetValueOrDefault(poolId) == roster.SinceOf(poolId))
        {
            return signal;
        }

        var rearmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return registered.TryUpdate(poolId, rearmed, signal) ? rearmed : registered.GetOrAdd(poolId, rearmed);
    }

    public async Task RegisterNowAsync(CancellationToken cancellationToken)
    {
        while (!await RoundAsync(cancellationToken).ConfigureAwait(false))
        {
            await Task.Delay(RetryAfterFailure, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> ReregisterAsync(string poolId, CancellationToken cancellationToken)
    {
        await round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return !PoolClientDemand.Serves(phase.Current)
                || roster.Connected().FirstOrDefault(pool => pool.PoolId == poolId) is not { } connected
                || await RegisterAsync(connected, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            round.Release();
        }
    }

    public bool IsRegistered(string poolId) => registered.ContainsKey(poolId) && SignalOf(poolId).Task.IsCompletedSuccessfully;

    public async Task<bool> RoundAsync(CancellationToken cancellationToken)
    {
        await round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var serving = PoolClientDemand.Serves(phase.Current);
            var connected = serving ? roster.Connected() : [];
            var results = await Task.WhenAll(connected.Select(pool => RegisterAsync(pool, cancellationToken))).ConfigureAwait(false);
            Retire(serving ? roster.Known() : new HashSet<string>());
            return results.All(registered => registered);
        }
        finally
        {
            round.Release();
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        removals.BeforeRemoval(UnregisterAsync);
        replicas.Changed += NoteDeparted;
        NoteDeparted();
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        replicas.Changed -= NoteDeparted;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RegisterInRoundsAsync(stoppingToken), ForgetDepartedAsync(stoppingToken));

    private void NoteDeparted()
    {
        lock (seenGate)
        {
            var active = replicas.Active.Select(active => active.ReplicaId).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in seenActive.Except(active))
            {
                departed.Writer.TryWrite(gone);
            }

            seenActive = active;
        }
    }

    private async Task ForgetDepartedAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var gone in departed.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await Task.WhenAll(roster.Connected().Select(pool => UnregisterFromAsync(pool.PoolId, pool.Client, gone))).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RegisterInRoundsAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(HostRegistryTimings.RegisterInterval, clock);
        var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        var connection = roster.NextConnectionAsync(stoppingToken);
        try
        {
            while (true)
            {
                var complete = await RoundAsync(stoppingToken).ConfigureAwait(false);
                var waits = new List<Task> { tick, connection };
                if (!complete)
                {
                    waits.Add(Task.Delay(RetryAfterFailure, clock, stoppingToken));
                }

                var first = await Task.WhenAny(waits).ConfigureAwait(false);
                if (first == tick)
                {
                    await tick.ConfigureAwait(false);
                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                else if (first == connection)
                {
                    await connection.ConfigureAwait(false);
                    connection = roster.NextConnectionAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void Retire(IReadOnlySet<string> present)
    {
        foreach (var poolId in published.Keys.Where(poolId => !present.Contains(poolId)).ToList())
        {
            if (published.TryRemove(poolId, out var gone))
            {
                Delete(gone);
            }
        }

        foreach (var poolId in observers.Pools.Where(poolId => !present.Contains(poolId)))
        {
            observers.Retire(poolId);
            registered.TryRemove(poolId, out _);
            registeredOver.TryRemove(poolId, out _);
        }
    }

    private void Delete(Published gone)
    {
        try
        {
            gone.Client.DeleteObjectReference<IPoolHostObserver>(gone.Reference);
        }
        catch (Exception exception)
        {
            LogNotDeleted(logger, exception.Message);
        }
    }

    private async Task<bool> RegisterAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = new CancellationTokenSource(HostRegistryTimings.RegisterInterval, clock);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            var over = roster.SinceOf(pool.PoolId);
            var reference = ReferenceFor(pool, observers.For(pool.PoolId));
            var registration = new BackendRegistration(replica.ReplicaId, AddressOf(egressEndpoint()), reference, process.Local.ProcessId.ToString("N"));
            await pool.Client.GetGrain<IHostRegistryGrain>(pool.PoolId).Register(registration).WaitAsync(bound.Token).ConfigureAwait(false);
            registeredOver[pool.PoolId] = over;
            registered.GetOrAdd(pool.PoolId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            triggerReloader.RequestSyncHere();
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotRegistered(logger, pool.PoolId, exception.Message);
            return false;
        }
    }

    private async Task UnregisterAsync(string poolId, IClusterClient client)
    {
        if (published.TryGetValue(poolId, out var registered) && ReferenceEquals(registered.Client, client))
        {
            await UnregisterFromAsync(poolId, client, replica.ReplicaId).ConfigureAwait(false);
        }
    }

    private async Task UnregisterFromAsync(string poolId, IClusterClient client, string replicaId)
    {
        try
        {
            using var limit = new CancellationTokenSource(UnregisterDeadline, clock);
            await client.GetGrain<IHostRegistryGrain>(poolId).Unregister(replicaId).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotUnregistered(logger, replicaId, poolId, exception.Message);
        }
    }

    private IPoolHostObserver ReferenceFor(ConnectedPool pool, PoolHostObserver observer)
    {
        if (published.TryGetValue(pool.PoolId, out var held) && ReferenceEquals(held.Client, pool.Client) && ReferenceEquals(held.Observer, observer))
        {
            return held.Reference;
        }

        var reference = pool.Client.CreateObjectReference<IPoolHostObserver>(observer);
        published[pool.PoolId] = new Published(pool.Client, observer, reference);
        return reference;
    }

    private static string? AddressOf((string Host, int Port)? endpoint) => endpoint switch
    {
        { } address when address.Host.Contains(':') => $"[{address.Host}]:{address.Port}",
        { } address => $"{address.Host}:{address.Port}",
        _ => null,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The host observer could not be registered with the pool {PoolId}; the next round tries again: {Reason}")]
    private static partial void LogNotRegistered(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The backend replica {ReplicaId} could not be unregistered from the pool {PoolId}; the pool forgets it when its registration expires: {Reason}")]
    private static partial void LogNotUnregistered(ILogger logger, string replicaId, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The observer reference of a retired pool client could not be deleted: {Reason}")]
    private static partial void LogNotDeleted(ILogger logger, string reason);

    private sealed record Published(IClusterClient Client, PoolHostObserver Observer, IPoolHostObserver Reference);
}
