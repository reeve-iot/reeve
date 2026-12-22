using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

internal interface IHostObservers
{
    Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, string>?> IncarnationsAsync(CancellationToken cancellationToken);

    Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken);
}

internal sealed class RegistryHostObservers(IGrainFactory grains, string poolId) : IHostObservers
{
    public Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken)
    {
        var registry = grains.GetGrain<IHostRegistryGrain>(poolId);
        return (home is null ? registry.Any() : registry.Home(home)).WaitAsync(cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, string>?> IncarnationsAsync(CancellationToken cancellationToken) =>
        grains.GetGrain<IHostRegistryGrain>(poolId).Incarnations().WaitAsync(cancellationToken);

    public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
        grains.GetGrain<IHostRegistryGrain>(poolId).Live().WaitAsync(cancellationToken);
}
