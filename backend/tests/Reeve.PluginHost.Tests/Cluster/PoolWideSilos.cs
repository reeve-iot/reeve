using Orleans;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Tests.Egress;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class ScriptedObservations : IPoolObservations
{
    private PoolObserved observed = Of([]);

    public static PoolObserved Of(IReadOnlyList<ObservedInstance> instances) =>
        new(1, "build-1", instances, new ObservationStamp(Guid.Empty, 1, 1));

    public static ObservedInstance Running(Guid instanceId, string pluginTypeId, params string[] contracts) =>
        Running(instanceId, pluginTypeId, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), contracts);

    public static ObservedInstance Running(Guid instanceId, string pluginTypeId, InstanceHealth health, params string[] contracts) =>
        new(instanceId, 1, new InstanceState.Running(contracts, new InstanceBuild(pluginTypeId, "sha", null, 0), ReadOnlyMemory<byte>.Empty, health, 1));

    public void Report(params ObservedInstance[] instances) => observed = Of(instances);

    public Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken) => Task.FromResult(observed);
}

internal sealed class PoolWideSilos : IAsyncDisposable
{
    public const string Fixture = "pool-fixture";

    private PoolWideSilos(FlowStepSilo observer, FlowStepSilo peer, ScriptedObservations observations)
    {
        Observer = observer;
        Peer = peer;
        Observations = observations;
    }

    public FlowStepSilo Observer { get; }

    public FlowStepSilo Peer { get; }

    public ScriptedObservations Observations { get; }

    public static async Task<PoolWideSilos> StartAsync()
    {
        var observations = new ScriptedObservations();
        var (observer, peer) = await FlowStepSilo.StartPairAsync(observations: observations);
        return new PoolWideSilos(observer, peer, observations);
    }

    public static async Task<Guid> StartedAsync(FlowStepSilo silo, string pluginTypeId = Fixture)
    {
        var id = Guid.NewGuid();
        var request = silo.Rig.CreateRequest(id);
        await Guarded.For(silo.Rig.CreateAsync(request with { Grant = request.Grant with { PluginTypeId = pluginTypeId } }), "the create");
        await Guarded.For(silo.Rig.StartInstanceAsync(id), "the start");
        return id;
    }

    public static ObservedInstance Observed(Guid instanceId, string pluginTypeId = Fixture) =>
        ScriptedObservations.Running(instanceId, pluginTypeId, InstanceContracts.Output, InstanceContracts.NotificationSink);

    public async Task<IOutputPluginLocator> LocatorOfAScopeOnTheObserverAsync()
    {
        var binding = Guid.NewGuid();
        await Guarded.For(Observer.Rig.OpenScopeAsync(binding), "the scope opening");
        return Observer.Rig.Types.HostServicesOf(binding)!.TryGet<IOutputPluginLocator>()!;
    }

    public static IOutputPluginLocator LocatorOfAStepOn(FlowStepSilo silo) =>
        silo.Rig.Host.OpenStepServices(Guid.NewGuid(), new StepScope(Guid.NewGuid(), null, null, PoolRig.ScopeGrantOf("sha"))).Services.TryGet<IOutputPluginLocator>()!;

    public static IOutputPluginLocator LocatorOfTheInstance(FlowStepSilo silo, Guid instanceId) =>
        silo.Rig.Host.HostServicesOf(instanceId)!.TryGet<IOutputPluginLocator>()!;

    public async ValueTask DisposeAsync()
    {
        await Observer.DisposeAsync();
        await Peer.DisposeAsync();
    }
}
