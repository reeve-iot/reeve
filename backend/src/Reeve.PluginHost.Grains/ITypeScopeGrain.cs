using Orleans;

namespace Reeve.PluginHost.Grains;

public interface ITypeScopeGrain : IGrainWithStringKey
{
    Task Open(ScopeOpen open);

    Task Close();

    Task<CallResult> Call(PoolCall call);
}
