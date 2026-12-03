using Reeve.PluginAbstractions;

namespace PoolLeasePlugin;

public sealed class LeaseRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new LeaseFactory()];
}
