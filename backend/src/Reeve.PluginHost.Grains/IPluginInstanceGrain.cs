using Orleans;

namespace Reeve.PluginHost.Grains;

public interface IPluginInstanceGrain : IGrainWithGuidKey
{
    Task<InstanceState> Start(InstanceBuild build);

    Task<InstanceState> Stop();

    Task<InstanceState> Reload(InstanceBuild build);

    Task<InstanceHealth> Health();

    Task<CallResult> Call(PoolCall call);
}
