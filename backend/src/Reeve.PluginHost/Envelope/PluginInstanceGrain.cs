using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class PluginInstanceGrain(
    PoolEnvelopeRuntime runtime,
    [PersistentState("drain")] IPersistentState<InstanceDrainState> persisted) : Grain, IPluginInstanceGrain
{
    private InstanceLifecycle lifecycle = null!;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        lifecycle = new InstanceLifecycle(this.GetPrimaryKey(), runtime.Lifecycle.Instances, runtime.Lifecycle.Specs, new PersistedDrain(persisted), runtime.Clock, runtime.Logger);
        return Task.CompletedTask;
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        await lifecycle.StopAsync().ConfigureAwait(true);

    public async Task<InstanceState> Start(InstanceBuild build, long generation) => Keep(await lifecycle.StartAsync(build, generation).ConfigureAwait(true));

    public async Task<InstanceState> Stop() => Release(await lifecycle.StopAsync().ConfigureAwait(true));

    public async Task<InstanceState> Reload(InstanceBuild build, long generation) => Keep(await lifecycle.ReloadAsync(build, generation).ConfigureAwait(true));

    public Task<InstanceHealth> Health() => lifecycle.HealthAsync();

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default) =>
        runtime.CallInstanceAsync(this.GetPrimaryKey(), call, cancellationToken);

    public Task Feed(FeedDelivery delivery)
    {
        if (lifecycle.IsRunning)
        {
            runtime.Lifecycle.Instances.Feed(this.GetPrimaryKey(), delivery);
        }

        return Task.CompletedTask;
    }

    private InstanceState Keep(InstanceState state)
    {
        if (state is InstanceState.Running)
        {
            DelayDeactivation(TimeSpan.MaxValue);
        }

        return state;
    }

    private InstanceState Release(InstanceState state)
    {
        if (state is InstanceState.Stopped)
        {
            DeactivateOnIdle();
        }

        return state;
    }

    private sealed class PersistedDrain(IPersistentState<InstanceDrainState> state) : IDrainStore
    {
        public byte[]? Held => state.State.Bytes;

        public async Task KeepAsync(byte[] bytes)
        {
            state.State.Bytes = bytes;
            await state.WriteStateAsync().ConfigureAwait(true);
        }

        public Task DiscardAsync() => state.ClearStateAsync();
    }
}
