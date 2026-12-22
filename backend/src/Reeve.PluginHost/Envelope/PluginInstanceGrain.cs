using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class PluginInstanceGrain(
    PoolEnvelopeRuntime runtime,
    LocalMigrants migrants,
    [PersistentState("drain")] IPersistentState<InstanceDrainState> persisted) : Grain, IPluginInstanceGrain, IGrainMigrationParticipant
{
    private InstanceLifecycle lifecycle = null!;
    private InstanceCarry arrived = new InstanceCarry.Idle();
    private InstanceCarry leaving = new InstanceCarry.Idle();
    private IGrainTimer? startTimer;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        lifecycle = new InstanceLifecycle(this.GetPrimaryKey(), runtime.Lifecycle.Instances, runtime.Lifecycle.Specs, new PersistedDrain(persisted), runtime.Clock, runtime.Logger);
        switch (arrived)
        {
            case InstanceCarry.Running running:
                startTimer = this.RegisterGrainTimer(
                    () => StartArrivedAsync(running),
                    new GrainTimerCreationOptions(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
                break;
            case InstanceCarry.Idle:
                break;
            default:
                throw new InvalidOperationException($"The carry {arrived.GetType().Name} is not a known case.");
        }

        return Task.CompletedTask;
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        migrants.Remove(this.GetGrainId());
        leaving = lifecycle.RunningBuild switch
        {
            { } running => new InstanceCarry.Running(running.Build, running.Generation),
            null => new InstanceCarry.Idle(),
        };
        await lifecycle.StopAsync().ConfigureAwait(true);
    }

    public async Task<InstanceState> Start(InstanceBuild build, long generation) => Keep(await lifecycle.StartAsync(build, generation).ConfigureAwait(true));

    public async Task<InstanceState> Stop() => Release(await lifecycle.StopAsync().ConfigureAwait(true));

    public async Task<InstanceState> Reload(InstanceBuild build, long generation) => Keep(await lifecycle.ReloadAsync(build, generation).ConfigureAwait(true));

    public void OnDehydrate(IDehydrationContext context) => InstanceCarryContext.Write(context, leaving);

    public void OnRehydrate(IRehydrationContext context) => arrived = InstanceCarryContext.Read(context, runtime.Logger);

    public Task<InstanceHealth> Health() => lifecycle.HealthAsync();

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default) =>
        runtime.CallInstanceAsync(this.GetPrimaryKey(), call, cancellationToken);

    public Task Feed(FeedDelivery delivery)
    {
        runtime.Lifecycle.Instances.Feed(this.GetPrimaryKey(), delivery);
        return Task.CompletedTask;
    }

    private async Task StartArrivedAsync(InstanceCarry.Running running)
    {
        startTimer?.Dispose();
        startTimer = null;
        Keep(await lifecycle.StartAsync(running.Build, running.Generation).ConfigureAwait(true));
    }

    private InstanceState Keep(InstanceState state)
    {
        if (state is InstanceState.Running)
        {
            DelayDeactivation(TimeSpan.MaxValue);
            migrants.Add(((IGrainBase)this).GrainContext);
        }
        else
        {
            migrants.Remove(this.GetGrainId());
        }

        return state;
    }

    private InstanceState Release(InstanceState state)
    {
        if (state is InstanceState.Stopped)
        {
            migrants.Remove(this.GetGrainId());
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
