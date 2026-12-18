using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolBindingReaperTests
{
    private readonly FakeTimeProvider clock = new();
    private readonly IInstanceSpecSource specs = Substitute.For<IInstanceSpecSource>();
    private const string Replica = "replica-a";

    private readonly PoolHostObservers observers = new(() => [], Replica, TimeProvider.System, NullLoggerFactory.Instance);
    private readonly Dictionary<Guid, long?> incarnations = [];
    private readonly PoolBindingReaper reaper;
    private static readonly IReadOnlySet<string> Known = new HashSet<string> { "pool-a" };

    public PoolBindingReaperTests() => reaper = new PoolBindingReaper(() => specs, () => observers, instanceId => incarnations.GetValueOrDefault(instanceId), Replica, clock);

    [Fact]
    public async Task A_pool_that_returns_after_its_bindings_were_released_hands_back_those_instances_once()
    {
        var instance = Guid.NewGuid();
        incarnations[instance] = 7;
        specs.ReleaseAllAsync(Arg.Any<PoolReplicaId>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([instance]));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace);
        (await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None)).Should().BeEmpty();

        var returned = await reaper.PassAsync(Known, Known, CancellationToken.None);
        var again = await reaper.PassAsync(Known, Known, CancellationToken.None);

        returned.Should().Equal(new ReapedInstance("pool-a", instance, 7));
        again.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_put_back_is_handed_out_again_at_the_next_pass_of_a_connected_pool()
    {
        var instance = Guid.NewGuid();
        specs.ReleaseAllAsync(Arg.Any<PoolReplicaId>()).Returns(Task.FromResult<IReadOnlyList<Guid>>([instance]));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace);
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        var first = await reaper.PassAsync(Known, Known, CancellationToken.None);

        reaper.PutBack(first.Single());
        var second = await reaper.PassAsync(Known, Known, CancellationToken.None);
        var third = await reaper.PassAsync(Known, Known, CancellationToken.None);

        second.Should().Equal(first);
        third.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_returns_within_the_grace_hands_back_nothing()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));

        (await reaper.PassAsync(Known, Known, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_bindings_of_a_pool_whose_client_is_lost_are_released_once_after_the_grace_and_not_before()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        await specs.DidNotReceiveWithAnyArgs().ReleaseAllAsync(default);

        clock.Advance(TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);

        await specs.Received(1).ReleaseAllAsync(observers.For("pool-a").ReplicaId);
    }

    [Fact]
    public async Task A_pool_that_connects_again_within_the_grace_keeps_its_bindings_and_starts_a_new_grace_when_it_is_lost_again()
    {
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, Known, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));

        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);
        clock.Advance(PoolBindingReaper.Grace - TimeSpan.FromSeconds(1));
        await reaper.PassAsync(Known, new HashSet<string>(), CancellationToken.None);

        await specs.DidNotReceiveWithAnyArgs().ReleaseAllAsync(default);
    }

    [Fact]
    public void A_running_instance_homed_on_this_replica_whose_binding_this_process_does_not_hold_is_handed_out_once_per_incarnation()
    {
        var lost = Guid.NewGuid();
        var held = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        var unhomed = Guid.NewGuid();
        var starting = Guid.NewGuid();
        specs.Holds(held, Arg.Any<PoolReplicaId>()).Returns(true);

        var first = reaper.Orphaned("pool-a", HomeRoster.Unknown, Observed(
            (lost, Running(7, Replica)), (held, Running(8, Replica)), (elsewhere, Running(9, "replica-b")), (unhomed, Running(10, null)), (starting, new InstanceState.Starting())));
        var again = reaper.Orphaned("pool-a", HomeRoster.Unknown, Observed((lost, Running(7, Replica))));
        var restarted = reaper.Orphaned("pool-a", HomeRoster.Unknown, Observed((lost, Running(11, Replica))));

        first.Should().Equal(new ReapedInstance("pool-a", lost, 7));
        again.Should().BeEmpty();
        restarted.Should().Equal(new ReapedInstance("pool-a", lost, 11));
    }

    [Fact]
    public void Whether_this_process_holds_a_binding_is_asked_of_the_observer_this_process_offers_the_pool()
    {
        var instance = Guid.NewGuid();
        specs.Holds(instance, observers.For("pool-a").ReplicaId).Returns(true);

        reaper.Orphaned("pool-a", HomeRoster.Unknown, Observed((instance, Running(7, Replica)))).Should().BeEmpty();
        reaper.Orphaned("pool-b", HomeRoster.Unknown, Observed((instance, Running(7, Replica)))).Should().ContainSingle();
    }

    [Fact]
    public void A_running_instance_homed_on_a_replica_that_left_the_registry_is_handed_out_once_per_incarnation_by_the_lowest_live_replica_only()
    {
        var departed = Guid.NewGuid();
        var alive = Guid.NewGuid();
        var observed = Observed((departed, Running(7, "replica-b")), (alive, Running(8, "replica-c")));

        var notLowest = reaper.Orphaned("pool-a", new HomeRoster(["replica-0", Replica, "replica-c"]), observed);
        var notListed = reaper.Orphaned("pool-a", new HomeRoster(["replica-c"]), observed);
        var unknown = reaper.Orphaned("pool-a", HomeRoster.Unknown, observed);
        var first = reaper.Orphaned("pool-a", new HomeRoster([Replica, "replica-c"]), observed);
        var again = reaper.Orphaned("pool-a", new HomeRoster([Replica, "replica-c"]), observed);
        var reloaded = reaper.Orphaned("pool-a", new HomeRoster([Replica, "replica-c"]), Observed((departed, Running(9, "replica-b"))));

        notLowest.Should().BeEmpty();
        notListed.Should().BeEmpty();
        unknown.Should().BeEmpty();
        first.Should().Equal(new ReapedInstance("pool-a", departed, 7));
        again.Should().BeEmpty();
        reloaded.Should().Equal(new ReapedInstance("pool-a", departed, 9));
    }

    [Fact]
    public void The_roster_is_needed_only_when_a_running_instance_is_homed_on_another_replica()
    {
        reaper.NeedsRoster(Observed((Guid.NewGuid(), Running(7, Replica)), (Guid.NewGuid(), Running(8, null)), (Guid.NewGuid(), new InstanceState.Starting()))).Should().BeFalse();
        reaper.NeedsRoster(Observed((Guid.NewGuid(), Running(7, Replica)), (Guid.NewGuid(), Running(8, "replica-b")))).Should().BeTrue();
    }

    private static PoolObserved Observed(params (Guid Instance, InstanceState State)[] instances) =>
        new(1, "build", [.. instances.Select(instance => new ObservedInstance(instance.Instance, 1, instance.State, []))], new ObservationStamp(Guid.Empty, 1, 1));

    private static InstanceState.Running Running(long incarnation, string? home) =>
        new([], new InstanceBuild("type", "sha", "digest", 1), Array.Empty<byte>(), new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), incarnation, home);
}
