using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Supervision;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class PoolSupervisorGrain(
    PoolEnvelopeRuntime runtime,
    LocalMigrants migrants,
    IClusterMembershipService membership,
    IClusterManifestProvider manifests,
    [PersistentState("supervisor")] IPersistentState<SupervisorState> persisted) : Grain, IPoolSupervisorGrain
{
    private SupervisorCore core = null!;
    private TypeReleaseFanOut release = null!;
    private PoolSpread spread = null!;
    private CancellationTokenSource? sweeping;
    private Task sweepRun = Task.CompletedTask;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        core = new SupervisorCore(new GrainInstanceControl(GrainFactory, runtime.Clock), new PersistedSupervisor(persisted), runtime.Clock, runtime.Lifecycle.Build, runtime.Logger);
        release = new TypeReleaseFanOut(new ClusterSilos(membership), new GrainSiloReleases(GrainFactory, runtime.Clock), runtime.Logger);
        spread = new PoolSpread(GrainFactory, membership, manifests, core, runtime.Clock);
        var initial = membership.CurrentSnapshot;
        await core.ResumeAsync(persisted.State).ConfigureAwait(true);
        sweeping = new CancellationTokenSource();
        sweepRun = new MembershipSweeper(membership.MembershipUpdates, initial, core.SweepAsync, runtime.Logger).RunAsync(sweeping.Token);
        migrants.Add(((IGrainBase)this).GrainContext);
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        migrants.Remove(this.GetGrainId());
        try
        {
            if (sweeping is not null)
            {
                await sweeping.CancelAsync().ConfigureAwait(true);
                await sweepRun.ConfigureAwait(true);
                sweeping.Dispose();
            }
        }
        finally
        {
            core.Close();
        }
    }

    public Task<PoolObserved> Ensure(DesiredInstances desired) => core.EnsureAsync(desired);

    public async Task<PoolObserved> Sweep()
    {
        await core.SweepAsync().ConfigureAwait(true);
        return core.Observed();
    }

    public Task ReleaseType(string pluginTypeId) => release.EnsureAsync(pluginTypeId, CancellationToken.None);

    public Task<PoolObserved> Observe() => Task.FromResult(core.Observed());

    public Task<SpreadAnswer> Spread() => spread.RunAsync();

    public Task<CallResult> Describe(TypeDescribe request) => runtime.DescribeTypeAsync(request, CancellationToken.None);

    public Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation) => core.OperateAsync(instanceId, operation);

    public Task Ended(Guid instanceId, long incarnation, Fault fault) => core.EndedAsync(instanceId, incarnation, fault);

    private sealed class PersistedSupervisor(IPersistentState<SupervisorState> state) : ISupervisorStore
    {
        public Task WriteAsync(SupervisorState snapshot)
        {
            state.State = snapshot;
            return state.WriteStateAsync();
        }
    }
}
