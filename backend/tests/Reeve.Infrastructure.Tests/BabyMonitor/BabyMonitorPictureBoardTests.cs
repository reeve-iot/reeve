using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorPictureBoardTests
{
    private static readonly BabyMonitorCameraRoute RouteA = new(Guid.NewGuid(), "a"), RouteB = new(Guid.NewGuid(), "b");
    private readonly FakeTimeProvider time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private readonly Guid camera = Guid.NewGuid(), other = Guid.NewGuid();

    private static IReadOnlyDictionary<Guid, BabyMonitorCameraRoute?> Targets(params (Guid Camera, BabyMonitorCameraRoute? Route)[] items)
        => items.ToDictionary(item => item.Camera, item => item.Route);

    [Fact]
    public void Targets_report_each_camera_with_its_route_and_without_a_warmup_stamp()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA), (other, null)), []);

        var targets = board.Targets();

        targets.Should().HaveCount(2);
        targets[camera].Should().Be(new BabyMonitorPictureTarget(RouteA, null));
        targets[other].Should().Be(new BabyMonitorPictureTarget(null, null));
    }

    [Fact]
    public void Setting_targets_replaces_the_set()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);
        board.SetTargets(Targets((other, RouteB)), []);

        board.Targets().Keys.Should().Equal(other);
    }

    [Fact]
    public void A_verdict_is_handed_out_once()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Failing });
        board.TakeNew().Should().BeEmpty();
    }

    [Fact]
    public void A_newer_verdict_replaces_one_nobody_has_taken()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);
        board.Record(camera, RouteA, BabyMonitorVerdict.Ok);

        board.TakeNew()[camera].Should().Be(BabyMonitorVerdict.Ok);
    }

    [Fact]
    public void A_null_verdict_is_not_recorded_and_leaves_a_pending_one_alone()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);
        board.Record(camera, RouteA, null);
        board.Record(other, RouteB, null);

        board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Failing });
    }

    [Fact]
    public void A_verdict_for_a_route_that_is_no_longer_the_targets_is_dropped()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteB)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.TakeNew().Should().BeEmpty();
    }

    [Fact]
    public void A_verdict_for_a_camera_that_is_not_a_target_is_dropped()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);
        board.SetTargets(Targets((other, RouteB)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.TakeNew().Should().BeEmpty();
    }

    [Fact]
    public void Removing_a_target_drops_its_pending_verdict_and_it_does_not_come_back_with_the_camera()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);
        board.Record(other, RouteB, BabyMonitorVerdict.Ok);

        board.SetTargets(Targets((other, RouteB)), []);
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);

        board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [other] = BabyMonitorVerdict.Ok });
    }

    [Fact]
    public void A_pending_verdict_for_an_old_route_is_dropped_when_the_target_moves_to_another_route()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.SetTargets(Targets((camera, RouteB)), []);

        board.TakeNew().Should().BeEmpty();
    }

    [Fact]
    public void A_pending_verdict_survives_a_target_set_that_keeps_its_camera_and_route()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA)), []);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.SetTargets(Targets((camera, RouteA)), []);

        board.TakeNew().Should().ContainKey(camera);
    }

    [Fact]
    public void Re_enabling_stamps_the_warmup_start_of_that_camera_only_and_the_stamp_outlives_later_target_sets()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);
        time.Advance(TimeSpan.FromSeconds(200));
        var stamp = time.GetTimestamp();

        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), [camera]);
        time.Advance(TimeSpan.FromSeconds(5));
        board.SetTargets(Targets((camera, RouteA), (other, RouteB)), []);

        board.Targets()[camera].WarmupFrom.Should().Be(stamp);
        board.Targets()[other].WarmupFrom.Should().BeNull();
    }

    [Fact]
    public void Re_enabling_a_camera_that_is_not_a_target_yet_still_stamps_it_for_when_it_becomes_one()
    {
        var board = new BabyMonitorPictureBoard(time);
        var stamp = time.GetTimestamp();
        board.SetTargets(Targets(), [camera]);
        time.Advance(TimeSpan.FromSeconds(30));

        board.SetTargets(Targets((camera, RouteA)), []);

        board.Targets()[camera].WarmupFrom.Should().Be(stamp);
    }

    [Fact]
    public void Clear_forgets_targets_pending_verdicts_and_stamps()
    {
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(Targets((camera, RouteA)), [camera]);
        board.Record(camera, RouteA, BabyMonitorVerdict.Failing);

        board.Clear();
        board.SetTargets(Targets((camera, RouteA)), []);

        board.TakeNew().Should().BeEmpty();
        board.Targets()[camera].WarmupFrom.Should().BeNull();
    }
}
