using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorLivenessTests
{
    private static readonly DateTimeOffset Origin = new(2026, 10, 8, 2, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = MonitorTimings.Default.EvaluatorStaleAfter;

    private static BabyMonitorStateResponse StateAt(DateTimeOffset serverTime, DateTimeOffset? committed) =>
        new(Guid.NewGuid(), serverTime, null, null, [], []) { EvaluatorLastCommittedAtUtc = committed };

    [Fact]
    public void Without_a_commit_the_start_answer_is_the_baseline_and_the_bound_itself_is_not_stale()
    {
        var start = Origin;

        BabyMonitorLiveness.IsEvaluatorStale(StateAt(start + StaleAfter, null), start, StaleAfter).Should().BeFalse();
        BabyMonitorLiveness.IsEvaluatorStale(StateAt(start + StaleAfter + TimeSpan.FromSeconds(1), null), start, StaleAfter).Should().BeTrue();
    }

    [Fact]
    public void A_commit_later_than_the_start_replaces_the_baseline()
    {
        var start = Origin;
        var commit = Origin + TimeSpan.FromMinutes(10);
        var serverTime = commit + StaleAfter;

        BabyMonitorLiveness.IsEvaluatorStale(StateAt(serverTime, commit), start, StaleAfter).Should().BeFalse("measured from the commit, not the old start");
        BabyMonitorLiveness.IsEvaluatorStale(StateAt(serverTime + TimeSpan.FromSeconds(1), commit), start, StaleAfter).Should().BeTrue();
    }

    [Fact]
    public void A_start_later_than_the_commit_replaces_the_baseline()
    {
        var commit = Origin;
        var start = Origin + TimeSpan.FromMinutes(10);
        var serverTime = start + StaleAfter;

        BabyMonitorLiveness.IsEvaluatorStale(StateAt(serverTime, commit), start, StaleAfter).Should().BeFalse("a re-created session restarts the clock");
        BabyMonitorLiveness.IsEvaluatorStale(StateAt(serverTime + TimeSpan.FromSeconds(1), commit), start, StaleAfter).Should().BeTrue();
    }

    [Fact]
    public void With_no_baseline_at_all_nothing_is_stale() =>
        BabyMonitorLiveness.IsEvaluatorStale(StateAt(Origin + TimeSpan.FromDays(1), null), null, StaleAfter).Should().BeFalse();

    [Fact]
    public void Only_motion_stuck_is_not_a_fault()
    {
        BabyMonitorLiveness.IsFault(BabyMonitorReasons.MotionStuck).Should().BeFalse();
        BabyMonitorLiveness.IsFault("camera-offline").Should().BeTrue();
        BabyMonitorLiveness.IsFault("no-picture").Should().BeTrue();
        BabyMonitorLiveness.IsFault("a-reason-from-a-newer-server").Should().BeTrue("an unknown reason must fail loud");
    }

    [Theory]
    [InlineData(LossKind.CameraOffline, BabyMonitorReasons.CameraOffline)]
    [InlineData(LossKind.NotListening, BabyMonitorReasons.NotListening)]
    [InlineData(LossKind.NoPicture, BabyMonitorReasons.NoPicture)]
    [InlineData(LossKind.CameraHealth, "a-reason-from-a-newer-server")]
    [InlineData(LossKind.CameraOffline, BabyMonitorReasons.NoPicture, BabyMonitorReasons.NotListening, BabyMonitorReasons.CameraOffline)]
    [InlineData(LossKind.NotListening, "a-reason-from-a-newer-server", BabyMonitorReasons.NoPicture, BabyMonitorReasons.NotListening)]
    public void Of_several_camera_faults_the_one_that_explains_the_most_is_named(LossKind expected, params string[] faults) =>
        BabyMonitorLiveness.CameraLoss(faults).Should().Be(expected);

    [Fact]
    public void Without_a_camera_fault_there_is_no_camera_loss() =>
        BabyMonitorLiveness.CameraLoss([]).Should().BeNull();
}
