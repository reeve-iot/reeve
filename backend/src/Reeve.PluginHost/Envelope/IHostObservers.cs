using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

internal interface IHostObservers
{
    Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken);
}

internal sealed class RegistryHostObservers(IGrainFactory grains, string poolId) : IHostObservers
{
    public Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken)
    {
        var registry = grains.GetGrain<IHostRegistryGrain>(poolId);
        return (home is null ? registry.Any() : registry.Home(home)).WaitAsync(cancellationToken);
    }
}
