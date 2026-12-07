using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class InstanceLaneTests
{
    [Fact]
    public void JoinableStart_returns_the_last_pending_start_or_restart_only()
    {
        var lane = new PluginInstanceManager.InstanceLane();
        var start = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        var restart = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Restart);
        lane.Pending.Add(start); lane.Pending.Add(restart);
        lane.JoinableStart().Should().BeSameAs(restart);
        restart.MarkSuperseded();
        lane.JoinableStart().Should().BeNull();
        lane.Pending.Clear();
        lane.Pending.Add(new(PluginInstanceManager.LaneRequestKind.Reload));
        lane.JoinableStart().Should().BeNull();
        lane.Pending.Clear();
        lane.Pending.Add(new(PluginInstanceManager.LaneRequestKind.Stop));
        lane.JoinableStart().Should().BeNull();
        lane.Pending.Clear();
        lane.Pending.Add(new(PluginInstanceManager.LaneRequestKind.Reload));
        lane.Pending[0].ReadSeq = 3;
        lane.HasStartReadOlderThan(5, 5).Should().BeTrue();
        lane.HasStartReadBefore(5).Should().BeTrue();
        lane.Pending.Clear();
        lane.JoinableStart().Should().BeNull();
    }

    [Fact]
    public void A_pending_reload_for_a_pool_counts_as_a_start_read_and_is_not_joined_by_a_start()
    {
        var lane = new PluginInstanceManager.InstanceLane();
        var reload = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.ReloadForPool, poolId: "second") { ReadSeq = 3 };
        lane.Pending.Add(reload);

        lane.JoinableStart().Should().BeNull();
        lane.HasStartReadOlderThan(5, 5).Should().BeTrue();
        lane.HasStartReadBefore(5).Should().BeTrue();
        reload.PoolId.Should().Be("second");
    }

    [Fact]
    public void SupersedeAll_marks_pending_operations_and_does_not_mark_later_operations()
    {
        var lane = new PluginInstanceManager.InstanceLane();
        var pending = new[] { new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start),
            new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Reload),
            new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Stop) };
        lane.Pending.AddRange(pending);
        lane.SupersedeAll().Should().BeEquivalentTo(pending);
        pending.Should().NotBeEmpty().And.OnlyContain(op => op.Superseded);
        var later = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        lane.Pending.Add(later);
        later.Superseded.Should().BeFalse();
    }

    [Fact]
    public void HasStartReadOlderThan_uses_read_revision_when_known_and_sequence_before_read()
    {
        var lane = new PluginInstanceManager.InstanceLane();
        var op = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start) { ReadSeq = 3, ReadRevision = 4 };
        lane.Pending.Add(op);
        lane.HasStartReadOlderThan(5, 5).Should().BeTrue();
        op.ReadRevision = 5;
        lane.HasStartReadOlderThan(5, 5).Should().BeFalse();
        op.ReadRevision = 6;
        lane.HasStartReadOlderThan(5, 5).Should().BeFalse();
        op.ReadSeq = null;
        lane.HasStartReadOlderThan(5, 5).Should().BeFalse();
        op.ReadSeq = 4; op.ReadRevision = null;
        lane.HasStartReadOlderThan(5, 5).Should().BeTrue();
        op.ReadSeq = 5;
        lane.HasStartReadOlderThan(5, 5).Should().BeFalse();
        op.ReadSeq = 3; op.MarkSuperseded();
        lane.HasStartReadOlderThan(5, 5).Should().BeFalse();
    }

    [Fact]
    public void HasStartReadBefore_uses_strict_sequence_and_ignores_unstamped_or_superseded()
    {
        var lane = new PluginInstanceManager.InstanceLane();
        var op = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        lane.Pending.Add(op);
        lane.HasStartReadBefore(5).Should().BeFalse();
        op.ReadSeq = 4; lane.HasStartReadBefore(5).Should().BeTrue();
        op.ReadSeq = 5; lane.HasStartReadBefore(5).Should().BeFalse();
        op.ReadSeq = 3; op.MarkSuperseded();
        lane.HasStartReadBefore(5).Should().BeFalse();
    }

    [Fact]
    public void MayPublish_requires_an_unsuperseded_uncancelled_start_token()
    {
        var operation = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        operation.MayPublish.Should().BeTrue();
        operation.MarkSuperseded(); operation.MayPublish.Should().BeFalse();
        var cancelled = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        cancelled.CancelAll(); cancelled.MayPublish.Should().BeFalse();
    }

    [Fact]
    public void A_caller_cancelled_start_is_not_joinable()
    {
        using var caller = new CancellationTokenSource();
        var operation = new PluginInstanceManager.LaneOperation(PluginInstanceManager.LaneRequestKind.Start);
        operation.RegisterCaller(caller.Token);
        var lane = new PluginInstanceManager.InstanceLane();
        lane.Pending.Add(operation);
        caller.Cancel();
        operation.Superseded.Should().BeFalse();
        operation.MayStart.Should().BeFalse();
        lane.JoinableStart().Should().BeNull();
    }
}
