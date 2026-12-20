using Orleans;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Tests.Egress;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class ScriptedObservations : IPoolObservations
{
    private PoolObserved observed = Of([]);

    public static PoolObserved Of(IReadOnlyList<ObservedInstance> instances) =>
        new(1, "build-1", instances, new ObservationStamp(Guid.Empty, 1, 1));

    public static ObservedInstance Running(Guid instanceId, string pluginTypeId, params string[] contracts) =>
        new(instanceId, 1, new InstanceState.Running(contracts, new InstanceBuild(pluginTypeId, "sha", null, 0), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1));

    public void Report(params ObservedInstance[] instances) => observed = Of(instances);

    public Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken) => Task.FromResult(observed);
}

internal sealed class PoolWideSilos : IAsyncDisposable
{
    public const string Fixture = "pool-fixture";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private bool peerStopped;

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
        var (observer, peer) = await FlowStepSilo.StartPairAsync(scopeObservations: observations);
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

    public async Task<Reeve.PluginAbstractions.IOutputPluginLocator> LocatorOfAScopeOnTheObserverAsync()
    {
        var binding = Guid.NewGuid();
        await Guarded.For(Observer.Rig.OpenScopeAsync(binding), "the scope opening");
        return Observer.Rig.Types.HostServicesOf(binding)!.TryGet<Reeve.PluginAbstractions.IOutputPluginLocator>()!;
    }

    public async Task StopPeerAsync()
    {
        peerStopped = true;
        await Peer.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    public async ValueTask DisposeAsync()
    {
        await Observer.DisposeAsync();
        if (!peerStopped)
        {
            await Peer.DisposeAsync();
        }
    }
}
