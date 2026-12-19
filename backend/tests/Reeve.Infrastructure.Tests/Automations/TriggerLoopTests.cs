using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerLoopTests
{
    [Fact]
    public async Task A_pooled_trigger_type_is_armed_by_the_leader_loop_once_and_by_the_every_replica_loop_never()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassesAsync(3, TriggerLoop.EveryReplica, TriggerLoop.Leader);

        rig.Pooled.Created.Should().Be(1);
        rig.Pooled.Started.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task A_trigger_that_reports_itself_lost_is_stopped_and_armed_again_by_the_next_leader_pass()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Pooled.Lost = true;

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Pooled.Stopped.Should().Be(1);
        rig.Pooled.Created.Should().Be(2);
        rig.Pooled.Started.Should().Be(2);
    }

    [Fact]
    public async Task A_trigger_that_does_not_report_itself_lost_is_left_armed_by_every_pass()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassesAsync(3, TriggerLoop.Leader);

        rig.Pooled.Created.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);
    }

    [Fact]
    public async Task A_restart_of_a_pooled_type_is_taken_by_the_leader_loop_and_left_pending_by_the_every_replica_loop()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.RequestTypeRestartHere(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Reloader.PendingTypeRestartCount.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(0);

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Reloader.PendingTypeRestartCount.Should().Be(0);
        rig.Pooled.Stopped.Should().Be(1);
        rig.Pooled.Created.Should().Be(2);
    }

    [Fact]
    public async Task Stopping_the_leader_lane_leaves_the_feed_lane_armed_and_stopping_the_feed_lane_leaves_the_leader_lane()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        rig.Add(TriggerLaneRig.FeedTypeId);
        await rig.PassesAsync(1, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        await rig.Runner.StopLeaderOwnedTriggersAsync();

        rig.Pooled.Stopped.Should().Be(1);
        rig.Feed.Stopped.Should().Be(0);

        await rig.PassAsync(TriggerLoop.Leader);
        await rig.Runner.StopFeedDrivenTriggersAsync();

        rig.Feed.Stopped.Should().Be(1);
        rig.Pooled.Stopped.Should().Be(1, "the second leader pass armed it again and the feed stop left it");
    }

    [Fact]
    public async Task Probes_that_hang_are_asked_together_and_bounded_and_neither_restart_their_triggers_nor_hold_up_the_other_lanes()
    {
        var rig = new TriggerLaneRig();
        for (var count = 0; count < 50; count++)
        {
            rig.Add(TriggerLaneRig.PooledTypeId);
        }

        rig.Add(TriggerLaneRig.LeaderTypeId);
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Pooled.HangProbe = true;
        rig.Leader.Lost = false;

        var pass = rig.PassAsync(TriggerLoop.Leader);
        await rig.Pooled.WhenProbingAsync(50);

        rig.Time.Advance(TriggerSyncRunner.TriggerProbeTimeout);
        await pass;

        rig.Pooled.Created.Should().Be(50, "a trigger whose probe gave no answer is kept");
        rig.Pooled.Stopped.Should().Be(0);
        rig.Leader.Created.Should().Be(1);
    }

    [Fact]
    public async Task Only_the_triggers_that_answered_not_open_are_restarted_when_others_give_no_answer()
    {
        var rig = new TriggerLaneRig();
        rig.Add(TriggerLaneRig.PooledTypeId);
        rig.Add(TriggerLaneRig.LeaderTypeId);
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Pooled.HangProbe = true;
        rig.Leader.Lost = true;

        var pass = rig.PassAsync(TriggerLoop.Leader);
        await rig.Pooled.WhenProbingAsync(1);

        rig.Time.Advance(TriggerSyncRunner.TriggerProbeTimeout);
        await pass;

        rig.Pooled.Stopped.Should().Be(0);
        rig.Leader.Stopped.Should().Be(1);
        rig.Leader.Created.Should().Be(2);
    }
}
