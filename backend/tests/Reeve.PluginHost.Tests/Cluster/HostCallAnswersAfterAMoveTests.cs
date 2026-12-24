using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class HostCallAnswersAfterAMoveTests
{
    private const string PoolId = "answers-after-a-move";

    private const string Third = "third";

    private static readonly InstanceBuild Build = new(InstanceMoveSilos.PluginType, "sha", null, 0);

    [Fact]
    public async Task An_instance_that_starts_on_another_silo_gets_the_answers_of_a_backend_connected_to_a_silo_that_knew_its_former_place()
    {
        using var probe = new ProbeFile();
        var storage = new SharedGrainStorage();
        var rigs = new Dictionary<string, PoolRig>();
        var replicas = new List<HostReplicas>();
        IPoolCaller CallerOf(string silo, IGrainFactory grains, BindingHomes homes)
        {
            var known = new HostReplicas(new RegistryHostObservers(grains, PoolId), homes, TimeProvider.System, NullLogger.Instance);
            replicas.Add(known);
            return new ObserverHostCaller(known, homes, TimeProvider.System, silo);
        }

        var (gateway, former) = await FlowStepSilo.StartPairAsync(storage: storage, hostCallers: CallerOf);
        await using var gatewaySilo = gateway;
        await using var formerSilo = former;
        await using var third = await FlowStepSilo.JoinAsync([gateway, former], storage, (grains, homes) => CallerOf(Third, grains, homes));
        rigs[InstanceMoveSilos.Source] = former.Rig;
        rigs[Third] = third.Rig;
        var client = await gateway.ClientAsync();
        var backend = new SpecBackend(silo => rigs[silo], probe);
        var reference = client.CreateObjectReference<IPoolHostObserver>(backend);
        await Guarded.For(client.GetGrain<IHostRegistryGrain>(PoolId).Register(new BackendRegistration(PoolRig.ReplicaId, null, reference, "incarnation")), "the registration of the backend");
        await Guarded.For(Task.WhenAll(replicas.Select(known => known.ReadAsync(CancellationToken.None))), "the read of the live backends on every silo");
        var id = Guid.NewGuid();
        var onFormer = former.Grains.GetGrain<IPluginInstanceGrain>(id);
        var first = await Guarded.For(InstanceMoveSilos.PlacedAsync(former, () => onFormer.Start(Build)), "the start on the first silo");
        var gone = former.WhenDeactivatedAsync(onFormer);
        await Guarded.For(onFormer.Stop(), "the stop on the first silo");
        await Guarded.For(gone, "the end of the activation on the first silo");

        var second = await Guarded.For(InstanceMoveSilos.PlacedAsync(third, () => third.Grains.GetGrain<IPluginInstanceGrain>(id).Start(Build)), "the start on another silo");

        first.Should().BeOfType<InstanceState.Running>();
        second.Should().BeOfType<InstanceState.Running>();
        backend.Askers.Should().Equal(InstanceMoveSilos.Source, Third);
        await Guarded.For(third.Grains.GetGrain<IPluginInstanceGrain>(id).Stop(), "the stop on the other silo");
        replicas.ForEach(known => known.Dispose());
        GC.KeepAlive(reference);
    }

    private sealed class SpecBackend(Func<string, PoolRig> rigOf, ProbeFile probe) : IPoolHostObserver
    {
        private readonly Lock gate = new();
        private readonly List<string> askers = [];

        public IReadOnlyList<string> Askers
        {
            get
            {
                lock (gate)
                {
                    return [.. askers];
                }
            }
        }

        public Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default)
        {
            var request = JsonSerializer.Deserialize(call.Payload.Span, PoolPluginJson.Default.InstanceSpecRequest)!;
            lock (gate)
            {
                askers.Add(call.Caller!);
            }

            var rig = rigOf(call.Caller!);
            var create = rig.CreateRequest(request.InstanceId, probe, ("drain", "state"));
            var spec = new InstanceSpecResponse(create with { Grant = rig.Files.Prepared(create.Grant) });
            return Task.FromResult<CallResult>(new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(spec, PoolPluginJson.Default.InstanceSpecResponse)));
        }
    }
}
