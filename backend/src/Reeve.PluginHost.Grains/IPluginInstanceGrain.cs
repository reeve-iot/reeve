using Orleans;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPluginInstanceGrain")]
public interface IPluginInstanceGrain : IGrainWithGuidKey
{
    [Alias("Start")]
    Task<InstanceState> Start(InstanceBuild build);

    [Alias("Stop")]
    Task<InstanceState> Stop();

    [Alias("Reload")]
    Task<InstanceState> Reload(InstanceBuild build);

    [Alias("Health")]
    Task<InstanceHealth> Health();

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Call")]
    Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default);
}
