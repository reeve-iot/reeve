using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneRestartTests
{
    [Fact]
    public async Task A_restart_of_a_pooled_type_restarts_its_host_lane_arm_in_the_every_replica_loop()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Pooled.Created.Should().Be(1);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Pooled.Stopped.Should().Be(1);
        rig.Pooled.Created.Should().Be(2);
        rig.Reloader.PendingTypeRestartCount.Should().Be(0);
    }

    [Fact]
    public async Task The_leader_loop_leaves_the_restart_of_a_host_lane_type_pending_for_the_other_loop()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.PendingTypeRestartCount.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task The_every_replica_loop_leaves_the_restart_of_a_leader_lane_type_pending_for_the_leader_loop()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.LeaderTypeId);
        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.LeaderTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Reloader.PendingTypeRestartCount.Should().Be(1);
        rig.Leader.Stopped.Should().Be(0);

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.PendingTypeRestartCount.Should().Be(0);
        rig.Leader.Stopped.Should().Be(1);
        rig.Leader.Created.Should().Be(2);
    }

    [Fact]
    public async Task A_restart_of_a_host_lane_type_at_a_replica_that_does_not_host_the_pool_arms_nothing()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedElsewhere();
        rig.Add(TriggerLaneRig.PooledTypeId);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.PooledTypeId);
        await rig.PassesAsync(2, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        rig.Pooled.Created.Should().Be(0);
        rig.Reloader.PendingTypeRestartCount.Should().Be(0);
    }

    [Fact]
    public async Task The_every_replica_loop_leaves_the_restart_of_a_feed_type_pending_for_the_leader_loop()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.FeedTypeId);
        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.FeedTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Reloader.PendingTypeRestartCount.Should().Be(1);
        rig.Feed.Stopped.Should().Be(0);

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.PendingTypeRestartCount.Should().Be(0);
        rig.Feed.Stopped.Should().Be(1);
        rig.Feed.Created.Should().Be(2);
    }
}
