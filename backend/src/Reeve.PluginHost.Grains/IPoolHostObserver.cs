using Orleans;

namespace Reeve.PluginHost.Grains;

public interface IPoolHostObserver : IGrainObserver
{
    Task<CallResult> HostCall(HostCall call);
}
