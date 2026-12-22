using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PooledInstanceSpecsTests
{
    private const string TypeId = "fixture.plugin";

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly PoolHostObservers observers = new(() => [], "replica-a", TimeProvider.System, NullLoggerFactory.Instance);
    private readonly ScriptedInstanceFacts facts = new();
    private readonly PooledInstanceSpecs specs;

    public PooledInstanceSpecsTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        var assembly = new ScriptedInstanceAssembly { Factory = () => throw new AssemblyReached() };
        var bindings = new PooledBindings();
        var hosts = new PooledInstanceHosts(facts, assembly, bindings, replica, new FakeTimeProvider(), NullLogger<PooledInstanceHosts>.Instance);
        specs = new PooledInstanceSpecs(
            () => throw new InvalidOperationException("The spec was refused later than it had to be."), hosts, assembly, bindings, () => observers, replica, Substitute.For<IPooledTypeJudge>(), NullLogger<PooledInstanceSpecs>.Instance);
        facts.Publish(Facts());
    }

    private static InstanceRowFacts Facts(string typeId = TypeId) => new(typeId, true, 1, null, "pool-a", PluginGrantTypeState.None);

    private PoolReplicaId Pool(string poolId) => observers.For(poolId).ReplicaId;

    private Task<InstanceSpecResponse> AssembleAsync(PoolReplicaId observer) =>
        specs.AssembleAsync(new InstanceSpecRequest(instanceId, TypeId, 5, "sha", null, null), observer, CancellationToken.None);

    private async Task<string> RefusalOf(PoolReplicaId observer)
    {
        var assemble = () => AssembleAsync(observer);
        return (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code;
    }

    [Fact]
    public async Task The_pool_of_the_type_gets_the_spec_of_an_enabled_instance_of_that_type_assembled()
    {
        var assemble = () => AssembleAsync(Pool("pool-a"));

        await assemble.Should().ThrowAsync<AssemblyReached>();
    }

    [Fact]
    public async Task Another_pool_asking_for_the_instance_of_a_type_assigned_elsewhere_is_refused_for_good()
    {
        (await RefusalOf(Pool("pool-b"))).Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public async Task An_instance_of_another_type_than_the_request_names_is_refused_for_good()
    {
        facts.Publish(Facts("other.plugin"));

        (await RefusalOf(Pool("pool-a"))).Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public async Task A_disabled_instance_is_refused_for_good_on_the_row_just_read_and_only_retried_on_an_earlier_read()
    {
        facts.Publish(Facts() with { IsEnabled = false });

        var onTheRow = await RefusalOf(Pool("pool-a"));
        var onAnEarlierRead = await RefusalOf(Pool("pool-a"));

        onTheRow.Should().Be(InstanceFaults.NotStartable);
        onAnEarlierRead.Should().Be(InstanceFaults.SpecUnavailable);
        InstanceFaults.IsRefusal(InstanceFaults.SpecUnavailable).Should().BeFalse();
    }

    [Fact]
    public async Task A_removed_instance_is_refused_for_good()
    {
        facts.Publish(null);

        (await RefusalOf(Pool("pool-a"))).Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public async Task An_instance_this_replica_has_not_heard_of_yet_is_started_from_its_row()
    {
        facts.Memory = null;

        var assemble = () => AssembleAsync(Pool("pool-a"));

        await assemble.Should().ThrowAsync<AssemblyReached>();
    }

    [Fact]
    public async Task A_request_over_a_replica_that_is_no_observer_of_a_pool_is_refused()
    {
        (await RefusalOf(PoolReplicaId.New())).Should().Be(InstanceFaults.NotStartable);
        facts.Reads.Should().Be(0);
    }

    private sealed class AssemblyReached : Exception;
}
