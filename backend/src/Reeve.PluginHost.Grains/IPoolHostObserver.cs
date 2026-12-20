using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolHostObserver")]
public interface IPoolHostObserver : IGrainObserver
{
    [AlwaysInterleave, ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("HostCall")]
    Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default);
}
