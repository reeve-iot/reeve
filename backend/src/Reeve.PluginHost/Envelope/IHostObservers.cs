using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

internal interface IHostObservers
{
    Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken);
}

internal sealed class RegistryHostObservers(IGrainFactory grains, string poolId) : IHostObservers
{
    public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
        grains.GetGrain<IHostRegistryGrain>(poolId).Live().WaitAsync(cancellationToken);
}
