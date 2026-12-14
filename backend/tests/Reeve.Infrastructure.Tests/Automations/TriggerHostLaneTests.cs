using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneTests
{
    private const int Passes = 6;

    [Fact]
    public async Task A_replica_that_holds_the_trigger_host_and_the_pool_arms_every_lane_once_and_stops_none_over_alternating_passes()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        rig.Add(TriggerLaneRig.LeaderTypeId);
        rig.Add(TriggerLaneRig.FeedTypeId);

        await rig.PassesAsync(Passes, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        rig.Pooled.Created.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
        rig.Leader.Created.Should().Be(1);
        rig.Leader.Stopped.Should().Be(0);
        rig.Feed.Created.Should().Be(1);
        rig.Feed.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task An_unclustered_backend_arms_a_pooled_trigger_in_the_leader_loop_and_never_in_the_every_replica_loop()
    {
        var rig = new TriggerLaneRig(clustered: false);
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Pooled.Created.Should().Be(0);

        await rig.PassAsync(TriggerLoop.Leader);
        await rig.PassesAsync(Passes, TriggerLoop.EveryReplica, TriggerLoop.Leader);

        rig.Pooled.Created.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task A_replica_that_does_not_hold_the_pool_arms_its_host_lane_trigger_in_neither_loop()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedElsewhere();
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassesAsync(Passes, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        rig.Pooled.Created.Should().Be(0);
    }

    [Theory]
    [InlineData(TriggerLoop.Leader)]
    [InlineData(TriggerLoop.EveryReplica)]
    public async Task A_type_that_turns_from_the_leader_lane_to_the_host_lane_here_stays_armed_without_a_stop_whichever_loop_passes_first(
        TriggerLoop first)
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Pooled.Created.Should().Be(1);

        rig.PoolBecomesSingleCopyHostedHere();
        var second = first == TriggerLoop.Leader ? TriggerLoop.EveryReplica : TriggerLoop.Leader;
        await rig.PassesAsync(Passes, first, second);

        rig.Pooled.Created.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task A_type_that_turns_to_the_host_lane_of_a_pool_hosted_elsewhere_is_stopped_by_the_leader_loop_at_its_next_pass()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.Leader);

        rig.PoolBecomesSingleCopyHostedElsewhere();
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Pooled.Stopped.Should().Be(0, "the every-replica loop does not own the lane the arm was made in");

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Pooled.Stopped.Should().Be(1);
        rig.Pooled.Created.Should().Be(1);
    }

    [Fact]
    public async Task A_host_lane_trigger_is_stopped_by_the_every_replica_loop_when_its_pool_is_no_longer_hosted_here()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Pooled.Created.Should().Be(1);

        rig.PoolBecomesSingleCopyHostedElsewhere();
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Pooled.Stopped.Should().Be(0, "the leader loop does not own the host lane");

        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Pooled.Stopped.Should().Be(1);
    }

    [Fact]
    public async Task Stopping_the_leader_lane_leaves_the_host_and_feed_lanes_armed_and_stopping_the_others_leaves_the_leader_lane()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        rig.Add(TriggerLaneRig.LeaderTypeId);
        rig.Add(TriggerLaneRig.FeedTypeId);
        await rig.PassesAsync(1, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        await rig.Runner.StopLeaderOwnedTriggersAsync();

        rig.Leader.Stopped.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0, "losing the trigger host leaves a host lane trigger armed");
        rig.Feed.Stopped.Should().Be(0);

        await rig.Runner.StopFeedDrivenTriggersAsync();

        rig.Pooled.Stopped.Should().Be(1);
        rig.Feed.Stopped.Should().Be(1);
        rig.Leader.Stopped.Should().Be(1);
    }

    [Fact]
    public async Task Each_loop_warns_once_about_a_dangling_device_reference_over_many_passes()
    {
        var log = new RecordingLog<TriggerSyncRunner>();
        var rig = new TriggerLaneRig(runnerLog: log) { DevicesExist = false };
        var row = rig.Add(TriggerLaneRig.FeedTypeId, configurationJson: $$"""{"deviceId":"{{Guid.NewGuid()}}"}""");

        await rig.PassesAsync(Passes, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        log.At(LogLevel.Warning).Where(line => line.Contains(row.Id.ToString())).Should().HaveCount(2);
    }
}
