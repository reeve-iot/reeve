using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostRuleTests
{
    private const string Garage = "garage";

    [Fact]
    public void A_clustered_backend_without_a_local_session_of_a_pool_that_connects_is_not_its_host()
    {
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas());

        rule.Holds(Garage).Should().BeTrue();
    }

    [Fact]
    public void An_unclustered_backend_never_holds_the_rule()
    {
        var rule = RuleOf(clustered: false, DefaultPoolLaunch.Child, new ControllableReplicas());

        rule.Holds(Garage).Should().BeFalse();
    }

    [Fact]
    public void The_launched_default_pool_never_holds_the_rule_on_a_cluster()
    {
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas());

        rule.Holds(PoolIds.Default).Should().BeFalse();
    }

    [Fact]
    public void A_connecting_default_pool_holds_the_rule_on_a_cluster_without_a_local_session()
    {
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.None, new ControllableReplicas());

        rule.Holds(PoolIds.Default).Should().BeTrue();
    }

    [Fact]
    public void A_backend_with_a_local_session_hosts_the_pool_and_does_not_hold_the_rule()
    {
        using var replicas = new ControllableReplicas();
        replicas.PublishIn(Garage);
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, replicas);

        rule.Holds(Garage).Should().BeFalse();
    }

    [Fact]
    public async Task A_backend_whose_session_was_lost_no_longer_hosts_the_pool_when_the_loss_is_observed()
    {
        using var replicas = new ControllableReplicas();
        var replica = replicas.PublishIn(Garage);
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, replicas);
        var heldAtLoss = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => heldAtLoss.TrySetResult(rule.Holds(Garage)));

        await replicas.LoseAsync(replica);

        (await heldAtLoss.Task.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
    }

    [Fact]
    public void A_pool_that_connects_on_a_cluster_has_a_single_copy_at_its_host_and_at_every_other_backend()
    {
        using var hosting = new ControllableReplicas();
        hosting.PublishIn(Garage);

        RuleOf(clustered: true, DefaultPoolLaunch.Child, hosting).SingleCopy(Garage).Should().BeTrue("the backend hosts the pool");
        RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas()).SingleCopy(Garage).Should().BeTrue("another backend hosts it");
    }

    [Fact]
    public void An_unclustered_backend_has_no_single_copy()
    {
        RuleOf(clustered: false, DefaultPoolLaunch.Child, new ControllableReplicas()).SingleCopy(Garage).Should().BeFalse();
    }

    [Fact]
    public void The_launched_default_pool_has_no_single_copy_on_a_cluster()
    {
        RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas()).SingleCopy(PoolIds.Default).Should().BeFalse();
    }

    [Fact]
    public void A_connecting_default_pool_has_a_single_copy_on_a_cluster()
    {
        RuleOf(clustered: true, DefaultPoolLaunch.None, new ControllableReplicas()).SingleCopy(PoolIds.Default).Should().BeTrue();
    }

    [Fact]
    public void A_type_has_a_single_copy_only_through_the_pool_it_is_placed_in()
    {
        var assignments = new FixedPoolAssignments();
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas(), assignments);

        rule.SingleCopyFor("blocks-only").Should().BeFalse("an unplaced type has no pool");
        assignments.Assign("blocks-only", Garage);
        rule.SingleCopyFor("blocks-only").Should().BeTrue();
        assignments.Assign("blocks-only", PoolIds.Default);
        rule.SingleCopyFor("blocks-only").Should().BeFalse("the launched default pool is one process of one backend");
    }

    [Fact]
    public void A_placed_type_is_held_elsewhere_while_this_backend_has_no_session_of_its_pool()
    {
        var assignments = new FixedPoolAssignments();
        assignments.Assign("blocks-only", Garage);
        var rule = RuleOf(clustered: true, DefaultPoolLaunch.Child, new ControllableReplicas(), assignments);

        rule.HeldPoolOf("blocks-only").Should().Be(Garage);
        rule.HoldsFor("blocks-only").Should().BeTrue();
        rule.HeldPoolOf("unplaced").Should().BeNull();
        rule.HoldsFor("unplaced").Should().BeFalse();
    }

    private static IPoolHostRule RuleOf(bool clustered, DefaultPoolLaunch launch, IPoolReplicas replicas, IPoolAssignments? assignments = null)
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        return new PoolHostRule(coordination, TestPoolLaunches.Of(launch), replicas, assignments ?? new FixedPoolAssignments());
    }
}
