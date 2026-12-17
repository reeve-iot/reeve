using Orleans;

namespace Reeve.PluginHost.Grains;

public interface IHostRegistryGrain : IGrainWithStringKey
{
    Task Register(BackendRegistration registration);

    Task<IPoolHostObserver?> Home(Guid binding, string? homeHint);
}
