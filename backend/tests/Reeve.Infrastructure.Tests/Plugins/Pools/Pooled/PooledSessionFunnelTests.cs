using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledSessionFunnelTests
{
    private const string Garage = "garage";

    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();
    private readonly IPoolCaller caller = Substitute.For<IPoolCaller>();
    private readonly PoolReplicaId replicaId = PoolReplicaId.New();
    private readonly Guid instanceId = Guid.NewGuid();

    private PooledSessionFunnel Funnel(PoolReplicaId? running, PoolLaunches? launches = null)
    {
        var calls = new PoolCalls(() => replicas, launches ?? TestPoolLaunches.Child());
        return new PooledSessionFunnel(calls, () => running, poolId: () => PoolIds.Default, pluginTypeId: "acme-lock");
    }

    [Fact]
    public async Task A_funnel_without_a_running_replica_throws_session_ended_and_the_mapping_is_the_pool_not_running_failure()
    {
        var failures = TestPoolLaunches.ChildFailures();
        var funnel = Funnel(running: null);

        var thrown = await FluentActions.Awaiting(() => Call(funnel)).Should().ThrowAsync<PoolCallException>();

        thrown.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        var mapped = (PooledPluginCallException)failures.Map(thrown.Which, PoolIds.Default);
        var direct = failures.PoolNotRunning(PoolIds.Default);
        mapped.GetType().Should().Be(direct.GetType());
        mapped.Code.Should().Be(direct.Code);
        mapped.Message.Should().Be(direct.Message);
        mapped.UnsettledPoolId.Should().Be(direct.UnsettledPoolId);
        mapped.Absence.Should().Be(direct.Absence);
    }

    [Fact]
    public async Task The_mapping_of_a_missing_replica_is_the_pool_not_running_failure_of_a_pool_that_connects_from_outside()
    {
        var failures = TestPoolLaunches.NoneFailures();
        var funnel = new PooledSessionFunnel(new PoolCalls(() => replicas, TestPoolLaunches.None()), () => null, () => Garage, "acme-lock");

        var thrown = await FluentActions.Awaiting(() => Call(funnel)).Should().ThrowAsync<PoolCallException>();

        var mapped = (PooledPluginCallException)failures.Map(thrown.Which, Garage);
        var direct = failures.PoolNotRunning(Garage);
        mapped.Message.Should().Be(direct.Message);
        mapped.Absence.Should().Be(direct.Absence);
        mapped.UnsettledPoolId.Should().Be(direct.UnsettledPoolId);
    }

    [Fact]
    public async Task A_running_replica_is_called_with_the_owner_class_deadline_and_token_given()
    {
        replicas.Find(replicaId).Returns(new PoolReplica(PoolIds.Default, replicaId, 1, caller, CancellationToken.None));
        caller.CallAsync(Arg.Any<string>(), Arg.Any<InstanceRef>(), Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<InstanceRef>>(),
                Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<PoolEmpty>>(), Arg.Any<PoolCallOptions>(), Arg.Any<CancellationToken>())
            .Returns(new PoolEmpty());
        using var cancellation = new CancellationTokenSource();

        await Funnel(replicaId).CallAsync(
            InputTargets.Resync, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty,
            TimeSpan.FromSeconds(7), PoolOwners.Instance(instanceId), PoolCallClass.Urgent, cancellation.Token);

        await caller.Received(1).CallAsync(
            InputTargets.Resync, new InstanceRef(instanceId), Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<InstanceRef>>(),
            Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<PoolEmpty>>(),
            new PoolCallOptions(TimeSpan.FromSeconds(7), Owner: PoolOwners.Instance(instanceId), Class: PoolCallClass.Urgent), cancellation.Token);
    }

    [Fact]
    public async Task A_replica_that_is_no_longer_published_ends_the_call_with_session_ended()
    {
        replicas.Find(replicaId).Returns((PoolReplica?)null);

        var thrown = await FluentActions.Awaiting(() => Call(Funnel(replicaId))).Should().ThrowAsync<PoolCallException>();

        thrown.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    private Task<PoolEmpty> Call(PooledSessionFunnel funnel) =>
        funnel.CallAsync(
            InputTargets.Resync, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty,
            TimeSpan.FromSeconds(30), PoolOwners.Instance(instanceId), PoolCallClass.Normal, CancellationToken.None);
}
