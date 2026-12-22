using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IHostRegistryGrain")]
public interface IHostRegistryGrain : IGrainWithStringKey
{
    [Alias("Register")]
    Task Register(BackendRegistration registration);

    [ReadOnly, Alias("Home")]
    Task<IPoolHostObserver?> Home(string replicaId);

    [ReadOnly, Alias("Any")]
    Task<IPoolHostObserver?> Any();

    [ReadOnly, Alias("Replicas")]
    Task<IReadOnlyList<string>?> Replicas();

    [ReadOnly, Alias("Incarnations")]
    Task<IReadOnlyDictionary<string, string>?> Incarnations();

    [ReadOnly, Alias("Live")]
    Task<LiveReplicas> Live();

    [Alias("Unregister")]
    Task Unregister(string replicaId);
}
