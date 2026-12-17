using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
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
    private readonly IPoolAssignments assignments = Substitute.For<IPoolAssignments>();
    private readonly ScriptedRows rows = new();

    public PooledInstanceSpecsTests() => assignments.PoolOf(TypeId).Returns("pool-a");

    private PoolReplicaId Pool(string poolId) => observers.For(poolId).ReplicaId;

    private PooledInstanceSpecs Specs()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        return new PooledInstanceSpecs(() => throw new AssemblyReached(), rows, new PooledBindings(), () => observers, () => assignments, replica, NullLogger<PooledInstanceSpecs>.Instance);
    }

    private InstanceSpecRequest Request(string typeId = TypeId, long generation = 5) => new(instanceId, typeId, generation);

    private static Reeve.Cluster.IGeneration Head(long head)
    {
        var generation = Substitute.For<Reeve.Cluster.IGeneration>();
        generation.Head.Returns(head);
        return generation;
    }

    [Fact]
    public async Task The_pool_of_the_type_gets_the_spec_of_an_enabled_instance_of_that_type_assembled()
    {
        rows.Read = new SpecRow(Head(5), new PluginInstanceRow(TypeId, true, 1));

        var assemble = () => Specs().AssembleAsync(Request(), Pool("pool-a"), CancellationToken.None);

        await assemble.Should().ThrowAsync<AssemblyReached>();
    }

    [Fact]
    public async Task Another_pool_asking_for_the_instance_of_a_type_assigned_elsewhere_is_refused_for_good()
    {
        rows.Read = new SpecRow(Head(5), new PluginInstanceRow(TypeId, true, 1));

        var assemble = () => Specs().AssembleAsync(Request(), Pool("pool-b"), CancellationToken.None);

        (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public async Task An_instance_of_another_type_than_the_request_names_is_refused_for_good()
    {
        rows.Read = new SpecRow(Head(5), new PluginInstanceRow("other.plugin", true, 1));

        var assemble = () => Specs().AssembleAsync(Request(), Pool("pool-a"), CancellationToken.None);

        (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public async Task A_disabled_or_removed_instance_is_refused_for_good_when_the_backend_has_caught_up()
    {
        rows.Read = new SpecRow(Head(6), new PluginInstanceRow(TypeId, false, 1));
        var disabled = () => Specs().AssembleAsync(Request(), Pool("pool-a"), CancellationToken.None);
        var removed = () =>
        {
            rows.Read = new SpecRow(Head(5), null);
            return Specs().AssembleAsync(Request(), Pool("pool-a"), CancellationToken.None);
        };

        (await disabled.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.NotStartable);
        (await removed.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.NotStartable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4L)]
    public async Task A_backend_behind_the_requested_generation_answers_a_code_that_retries(long? head)
    {
        rows.Read = new SpecRow(head is { } value ? Head(value) : null, null);

        var assemble = () => Specs().AssembleAsync(Request(), Pool("pool-a"), CancellationToken.None);

        (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.SpecUnavailable);
        InstanceFaults.IsRefusal(InstanceFaults.SpecUnavailable).Should().BeFalse();
    }

    [Fact]
    public async Task A_lagging_assignment_of_another_pool_is_retried_and_not_refused_for_good()
    {
        rows.Read = new SpecRow(Head(4), new PluginInstanceRow(TypeId, true, 1));

        var assemble = () => Specs().AssembleAsync(Request(), Pool("pool-b"), CancellationToken.None);

        (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.SpecUnavailable);
    }

    [Fact]
    public async Task A_request_over_a_replica_that_is_no_observer_of_a_pool_is_refused()
    {
        rows.Read = new SpecRow(Head(5), new PluginInstanceRow(TypeId, true, 1));

        var assemble = () => Specs().AssembleAsync(Request(), PoolReplicaId.New(), CancellationToken.None);

        (await assemble.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public void An_unreadable_secret_is_a_fault_that_backs_off_and_not_one_that_stands()
    {
        InstanceFaults.IsRefusal(InstanceFaults.SecretsUnreadable).Should().BeFalse();
        InstanceFaults.IsRefusal(InstanceFaults.NotStartable).Should().BeTrue();
    }

    [Fact]
    public void The_step_budget_of_a_lifecycle_is_the_budget_of_a_plugin_lifecycle_call_today()
    {
        SupervisorTimings.StepBudget.Should().Be(PluginLifecycleCall.Budget);
    }

    private sealed class AssemblyReached : Exception;

    private sealed class ScriptedRows : IInstanceSpecRows
    {
        public SpecRow Read { get; set; }

        public Task<SpecRow> ReadAsync(Guid instanceId, CancellationToken cancellationToken) => Task.FromResult(Read);
    }
}
