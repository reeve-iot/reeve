using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPluginInstanceGrain")]
public interface IPluginInstanceGrain : IGrainWithGuidKey
{
    [ResponseTimeout(Supervision.SupervisorTimings.LifecycleCeiling)]
    [Alias("Start")]
    Task<InstanceState> Start(InstanceBuild build);

    [ResponseTimeout(Supervision.SupervisorTimings.LifecycleCeiling)]
    [Alias("Stop")]
    Task<InstanceState> Stop();

    [ResponseTimeout(Supervision.SupervisorTimings.LifecycleCeiling)]
    [Alias("Reload")]
    Task<InstanceState> Reload(InstanceBuild build);

    [Alias("Health")]
    Task<InstanceHealth> Health();

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Call")]
    Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default);

    [OneWay]
    [Alias("Feed")]
    Task Feed(FeedDelivery delivery);
}
