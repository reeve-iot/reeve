using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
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

    private static PoolHostRule RuleOf(bool clustered, DefaultPoolLaunch launch, IPoolReplicas replicas)
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        return new PoolHostRule(coordination, TestPoolLaunches.Of(launch), replicas);
    }
}
