using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class LeaseHostEndpointsTests
{
    [Fact]
    public async Task The_three_targets_reach_the_registry_for_the_bound_instance()
    {
        var lease = new FakeTimedLease("bridge-1", TimeSpan.FromSeconds(27));
        await using var rig = await EndpointRig.StartAsync(ScriptedOwnership.Handing(lease));

        var acquired = await rig.CallAsync(LeaseTargets.Acquire, new LeaseAcquireRequest(rig.Binding.SubjectId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);
        var checkedLeases = await rig.CallAsync(LeaseTargets.Check, new LeaseCheckRequest(rig.Binding.SubjectId, [acquired.LeaseId!]), PoolLeaseJson.Default.LeaseCheckRequest, PoolLeaseJson.Default.LeaseCheckResponse);
        await rig.CallAsync(LeaseTargets.Release, new LeaseReleaseRequest(rig.Binding.SubjectId, acquired.LeaseId!), PoolLeaseJson.Default.LeaseReleaseRequest, PoolProtocolJson.Default.PoolEmpty);

        acquired.ValidForMs.Should().Be(27_000);
        checkedLeases.Held.Should().Equal(new LeaseValidity(acquired.LeaseId!, 27_000));
        lease.Disposals.Should().Be(1);
        rig.Leases.HeldBy(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task An_instance_bound_to_another_replica_is_refused_instance_unknown()
    {
        var lease = new FakeTimedLease("bridge-1", TimeSpan.FromSeconds(27));
        await using var rig = await EndpointRig.StartAsync(ScriptedOwnership.Handing(lease), bindToAnotherReplica: true);
        var instanceId = rig.Binding.SubjectId;

        var acquire = () => rig.CallAsync(LeaseTargets.Acquire, new LeaseAcquireRequest(instanceId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);
        var check = () => rig.CallAsync(LeaseTargets.Check, new LeaseCheckRequest(instanceId, ["a"]), PoolLeaseJson.Default.LeaseCheckRequest, PoolLeaseJson.Default.LeaseCheckResponse);
        var release = () => rig.CallAsync(LeaseTargets.Release, new LeaseReleaseRequest(instanceId, "a"), PoolLeaseJson.Default.LeaseReleaseRequest, PoolProtocolJson.Default.PoolEmpty);

        (await acquire.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await check.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await release.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        lease.Disposals.Should().Be(0);
    }

    [Fact]
    public async Task A_failure_of_the_acquire_answers_host_failed()
    {
        var ownership = new ScriptedOwnership((_, _) => throw new IOException("the database is gone"));
        await using var rig = await EndpointRig.StartAsync(ownership);

        var acquire = () => rig.CallAsync(LeaseTargets.Acquire, new LeaseAcquireRequest(rig.Binding.SubjectId, "bridge-1"), PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse);

        var failed = await acquire.Should().ThrowAsync<PoolCallException>();
        failed.Which.Code.Should().Be(HostFaultCodes.HostFailed);
        failed.Which.Message.Should().Contain("the database is gone");
        rig.Leases.HeldBy(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_check_naming_more_leases_than_the_limit_is_refused_malformed_request()
    {
        await using var rig = await EndpointRig.StartAsync(ScriptedOwnership.Handing());
        var ids = Enumerable.Range(0, LeaseWireLimits.MaxLeasesPerInstance + 1).Select(index => $"id-{index}").ToList();

        var check = () => rig.CallAsync(LeaseTargets.Check, new LeaseCheckRequest(rig.Binding.SubjectId, ids), PoolLeaseJson.Default.LeaseCheckRequest, PoolLeaseJson.Default.LeaseCheckResponse);

        (await check.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    private sealed class EndpointRig : IAsyncDisposable
    {
        private readonly SessionPair pair = new();
        private readonly PoolReplica replica;
        private readonly PooledBindings instances;

        private EndpointRig(IPluginConnectionOwnership ownership, bool bindToAnotherReplica)
        {
            replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            var replicas = Substitute.For<IPoolReplicas>();
            replicas.Find(replica.ReplicaId).Returns(replica);
            var host = Substitute.For<IPluginHostServices>();
            host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
            Binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), bindToAnotherReplica ? PoolReplicaId.New() : replica.ReplicaId, host);
            instances = new PooledBindings();
            instances.Bind(Binding);
            Leases = new PooledLeases(new PoolCalls(() => replicas, TestPoolLaunches.Child()), Options.Create(new ClusterMutexOptions()), new FakeTimeProvider(), NullLogger<PooledLeases>.Instance, new FakeHostLifetime());
            new LeaseHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance), Leases).Register(pair.A, replica.ReplicaId);
        }

        public PooledBinding Binding { get; }

        public PooledLeases Leases { get; }

        public static async Task<EndpointRig> StartAsync(IPluginConnectionOwnership ownership, bool bindToAnotherReplica = false)
        {
            var rig = new EndpointRig(ownership, bindToAnotherReplica);
            await rig.pair.StartAsync();
            return rig;
        }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseInfo) =>
            pair.B.CallAsync(target, request, requestInfo, responseInfo, null, BindingMeta.For(instances, replica.ReplicaId, request, requestInfo), CancellationToken.None).WaitAsync(LeaseRig.Guard);

        public ValueTask DisposeAsync() => pair.DisposeAsync();
    }
}
