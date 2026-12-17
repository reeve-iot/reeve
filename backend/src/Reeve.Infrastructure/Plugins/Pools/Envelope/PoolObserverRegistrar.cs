using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed partial class PoolObserverRegistrar(
    IPoolClientRoster roster,
    PoolHostObservers observers,
    IReplicaIdentity replica,
    Func<(string Host, int Port)?> egressEndpoint,
    TimeProvider clock,
    ILogger<PoolObserverRegistrar> logger) : BackgroundService
{
    private readonly Dictionary<string, Published> published = new(StringComparer.Ordinal);

    public async Task RoundAsync(CancellationToken cancellationToken)
    {
        var connected = roster.Connected();
        foreach (var pool in connected)
        {
            await RegisterAsync(pool, cancellationToken).ConfigureAwait(false);
        }

        var present = connected.Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in published.Keys.Where(poolId => !present.Contains(poolId)).ToList())
        {
            published.Remove(gone);
        }

        observers.Retain(present);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(HostRegistryTimings.RegisterInterval, clock);
        try
        {
            do
            {
                await RoundAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RegisterAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        try
        {
            var observer = observers.For(pool.PoolId);
            var reference = ReferenceFor(pool, observer);
            var registration = new BackendRegistration(replica.ReplicaId, AddressOf(egressEndpoint()), reference);
            await pool.Client.GetGrain<IHostRegistryGrain>(pool.PoolId).Register(registration).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            published.Remove(pool.PoolId);
            LogNotRegistered(logger, pool.PoolId, exception.Message);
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

    private sealed record Published(IClusterClient Client, PoolHostObserver Observer, IPoolHostObserver Reference);
}
