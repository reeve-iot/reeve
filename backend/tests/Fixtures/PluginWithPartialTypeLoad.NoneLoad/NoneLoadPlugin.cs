using PluginWithPartialTypeLoad.Missing;
using Reeve.PluginAbstractions;

namespace PluginWithPartialTypeLoad.NoneLoad;

public sealed class NoneLoadTriggers : MissingBase, ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [];
}

public sealed class NoneLoadBlocks : MissingBase
{
}
