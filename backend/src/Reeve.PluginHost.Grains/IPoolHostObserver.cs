using Orleans;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolHostObserver")]
public interface IPoolHostObserver : IGrainObserver
{
    [Alias("HostCall")]
    Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default);
}
