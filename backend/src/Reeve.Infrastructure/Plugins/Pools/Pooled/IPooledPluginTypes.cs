using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPluginTypes
{
    PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath);
}

public abstract record PooledTypeSelection
{
    private PooledTypeSelection() { }

    public sealed record Selected(IPluginFactory Factory, string? Version) : PooledTypeSelection;

    public sealed record Refused(string Code, string Problem, bool RepeatsOnBoot) : PooledTypeSelection
    {
        public bool UpgradeHostCures { get; init; }

        public string Occurrence => NativePluginRefusals.Occurrence(Code, Problem);
    }
}
