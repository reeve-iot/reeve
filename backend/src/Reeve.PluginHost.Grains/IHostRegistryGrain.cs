using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IHostRegistryGrain")]
public interface IHostRegistryGrain : IGrainWithStringKey
{
    [Alias("Register")]
    Task Register(BackendRegistration registration);

    [ReadOnly, Alias("Live")]
    Task<LiveReplicas> Live();

    [Alias("Unregister")]
    Task Unregister(string replicaId);
}
