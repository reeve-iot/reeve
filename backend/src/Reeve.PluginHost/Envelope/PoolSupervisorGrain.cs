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
    [PersistentState("supervisor")] IPersistentState<SupervisorState> persisted) : Grain, IPoolSupervisorGrain
{
    private SupervisorCore core = null!;
    private TypeReleaseFanOut release = null!;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        migrants.Add(this.GetGrainId());
        core = new SupervisorCore(new GrainInstanceControl(GrainFactory, runtime.Clock), new PersistedSupervisor(persisted), runtime.Clock, runtime.Lifecycle.Build, runtime.Logger);
        release = new TypeReleaseFanOut(new ClusterSilos(membership), new GrainSiloReleases(GrainFactory, runtime.Clock), runtime.Logger);
        return core.ResumeAsync(persisted.State);
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        migrants.Remove(this.GetGrainId());
        core.Close();
        return Task.CompletedTask;
    }

    public Task<PoolObserved> Ensure(DesiredInstances desired) => core.EnsureAsync(desired);

    public Task ReleaseType(string pluginTypeId) => release.EnsureAsync(pluginTypeId, CancellationToken.None);

    public Task<PoolObserved> Observe() => Task.FromResult(core.Observed());

    public Task<CallResult> Describe(TypeDescribe request) => runtime.DescribeTypeAsync(request, CancellationToken.None);

    public Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation, long generation) => core.OperateAsync(instanceId, operation, generation);

    private sealed class PersistedSupervisor(IPersistentState<SupervisorState> state) : ISupervisorStore
    {
        public Task WriteAsync(SupervisorState snapshot)
        {
            state.State = snapshot;
            return state.WriteStateAsync();
        }
    }
}
