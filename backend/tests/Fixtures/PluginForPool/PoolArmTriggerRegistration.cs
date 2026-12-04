using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class PoolArmTriggerRegistration : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() =>
        [new PoolFiringTriggerFactory(), new PoolGatedStartTriggerFactory()];
}
