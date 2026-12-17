using Orleans;
using Orleans.Concurrency;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class PluginInstanceGrain(PoolEnvelopeRuntime runtime) : Grain, IPluginInstanceGrain
{
    public Task<InstanceState> Start(InstanceBuild build) => throw NotYet();

    public Task<InstanceState> Stop() => throw NotYet();

    public Task<InstanceState> Reload(InstanceBuild build) => throw NotYet();

    public Task<InstanceHealth> Health() => throw NotYet();

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default) =>
        runtime.CallInstanceAsync(this.GetPrimaryKey(), call, cancellationToken);

    private static NotSupportedException NotYet() =>
        new("The lifecycle of a plugin instance grain is driven by the pool supervisor, which a later change adds.");
}
