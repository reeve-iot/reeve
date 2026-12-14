using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PoolFixtureRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new PoolFixtureFactory(), new PoolFixtureJsonFactory(), new PoolFixtureBareFactory(), new PoolFixtureNoFlowsFactory(), new PoolFixtureRepairFactory(), new PoolFixtureRemoteFactory()];
}
