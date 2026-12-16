using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostRefusalsTests : IAsyncLifetime
{
    private const string Garage = "garage";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private readonly IPoolHostTable table = Substitute.For<IPoolHostTable>();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly Guid instanceId = Guid.NewGuid();
    private PooledRig rig = null!;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        rig.Assignments.Assign(PooledRig.FixtureTypeId, Garage);
        rule.PlacedBy(rig.Assignments);
    }

    public async ValueTask DisposeAsync() => await rig.DisposeAsync();

    [Fact]
    public async Task A_pool_with_a_host_names_the_replica_that_hosts_it()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-1")]));

        var refusal = await Refusals().ForInstanceAsync(instanceId, PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin instance '{instanceId}' runs in the pool '{Garage}', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task A_pool_no_replica_hosts_now_says_so()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([]));

        var refusal = await Refusals().ForInstanceAsync(instanceId, PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin instance '{instanceId}' runs in the pool '{Garage}', which no replica hosts now. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task A_host_table_that_could_not_be_read_says_the_host_is_not_known()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.NotKnown);

        var refusal = await Refusals().ForInstanceAsync(instanceId, PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin instance '{instanceId}' runs in the pool '{Garage}', whose host is not known now. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task The_type_of_an_instance_that_is_not_running_comes_from_the_committed_rows_when_the_caller_names_none()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-1")]));
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(PluginInstanceState.Build(
            [(instanceId, PooledRig.FixtureTypeId, true, 1)], previous: null));
        generations.Current.Returns(generation);

        var refusal = await Refusals().ForInstanceAsync(instanceId, null, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Contain($"'{instanceId}'").And.Contain("hosted by replica 'reeve-1'");
    }

    [Fact]
    public async Task An_instance_this_replica_hosts_is_not_refused_and_the_table_is_not_read()
    {
        var refusal = await Refusals().ForInstanceAsync(instanceId, PooledRig.FixtureTypeId, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task An_instance_of_a_type_that_does_not_run_in_a_pool_is_never_refused()
    {
        rule.HostedElsewhere(PoolIds.Default, Garage);

        var refusal = await Refusals().ForInstanceAsync(instanceId, "local-type", CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task An_instance_of_an_unknown_type_is_never_refused()
    {
        rule.HostedElsewhere(PoolIds.Default, Garage);
        generations.Current.Returns((IGeneration?)null);

        var refusal = await Refusals().ForInstanceAsync(instanceId, null, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
    }

    [Fact]
    public async Task A_pooled_type_names_the_type_and_the_host()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-2")]));

        var refusal = await Refusals().ForPooledTypeAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin type 'pool-fixture' runs in the pool '{Garage}', hosted by replica 'reeve-2'. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task A_pooled_type_of_a_pool_this_replica_hosts_is_not_refused()
    {
        var refusal = await Refusals().ForPooledTypeAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
    }

    [Fact]
    public async Task An_assignment_names_the_type_the_pool_and_the_host()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(Garage, "reeve-2")]));

        var refusal = await Refusals().ForAssignmentAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);

        refusal!.Message.Should().Be(
            $"The plugin type 'pool-fixture' cannot be assigned to the pool '{Garage}' by this replica: the pool is hosted by replica 'reeve-2'. This replica cannot reach it (not_pool_host).");
    }

    [Fact]
    public async Task An_assignment_to_a_pool_no_replica_hosts_or_whose_host_is_not_known_says_which()
    {
        rule.HostedElsewhere(Garage);
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([]), PoolHosts.NotKnown);

        var none = await Refusals().ForAssignmentAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);
        var unknown = await Refusals().ForAssignmentAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);

        none!.Message.Should().Contain("no replica reports the pool now").And.Contain("host is running with its token").And.Contain("try again");
        none.Message.Should().NotContain("not connected");
        unknown!.Message.Should().Contain("cannot be told now").And.Contain("Try again shortly");
        unknown.Message.Should().NotContain("Pools tab");
    }

    [Fact]
    public async Task An_assignment_to_a_pool_this_replica_hosts_is_not_refused_and_the_table_is_not_read()
    {
        var refusal = await Refusals().ForAssignmentAsync("pool-fixture", Garage, CancellationToken.None).WaitAsync(HangGuard);

        refusal.Should().BeNull();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    private PoolHostRefusals Refusals()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PooledRig.FixtureTypeId] = rig.Factory },
            new DiscoveryMatcherIndex([]));
        return new PoolHostRefusals(rule, () => table, generations, new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>()));
    }

    private static PoolHost HostOf(string poolId, string replicaId) =>
        new(poolId, replicaId, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, "build-1", []);
}
