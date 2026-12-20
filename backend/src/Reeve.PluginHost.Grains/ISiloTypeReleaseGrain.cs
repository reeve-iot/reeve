using Orleans;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.ISiloTypeReleaseGrain")]
public interface ISiloTypeReleaseGrain : IGrainWithStringKey
{
    [Alias("Release")]
    Task<CallResult> Release(string pluginTypeId);
}
