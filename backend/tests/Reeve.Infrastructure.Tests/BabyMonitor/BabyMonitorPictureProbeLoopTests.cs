using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorPictureProbeLoopTests
{
    private readonly Guid camera = Guid.NewGuid(), other = Guid.NewGuid();
    private readonly BabyMonitorCameraRoute route = new(Guid.NewGuid(), "a"), otherRoute = new(Guid.NewGuid(), "b");

    private sealed class Probe : IBabyMonitorPictureProbe
    {
        private readonly object gate = new();
        public readonly List<(BabyMonitorCameraRoute Route, bool Warmup)> Calls = [];
        public Func<BabyMonitorCameraRoute, bool, CancellationToken, Task<BabyMonitorVerdict?>> Behaviour = (_, _, _) => Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Ok);
        public int Count { get { lock (gate) return Calls.Count; } }
        public Task<BabyMonitorVerdict?> ProbeAsync(BabyMonitorCameraRoute route, bool withinWarmup, CancellationToken ct)
        {
            lock (gate) Calls.Add((route, withinWarmup));
            return Behaviour(route, withinWarmup, ct);
        }
    }

    private sealed class Rig
    {
        public readonly FakeTimeProvider Time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        public readonly BabyMonitorPictureBoard Board;
        public readonly Probe Probe = new();
        public readonly BabyMonitorTestLogger<BabyMonitorPictureProbeLoop> Logger = new();
        public readonly BabyMonitorPictureProbeLoop Loop;
        public Rig(BabyMonitorOptions? options = null)
        {
            Board = new(Time);
            Loop = new(Board, Probe, Options.Create(options ?? new BabyMonitorOptions()), Time, Logger);
        }
        public void WaitForCalls(int count) => SpinWait.SpinUntil(() => Probe.Count >= count, TimeSpan.FromSeconds(5)).Should().BeTrue("the probe starts off the round's thread");
        public async Task RoundAsync(BabyMonitorPictureProbeLoop.RunState run, CancellationToken ct = default)
        {
            Loop.Round(run, ct);
            await run.Settled();
        }
    }

    private static IReadOnlyDictionary<Guid, BabyMonitorCameraRoute?> Targets(params (Guid Camera, BabyMonitorCameraRoute? Route)[] items)
        => items.ToDictionary(item => item.Camera, item => item.Route);

    [Fact]
    public async Task A_target_is_probed_once_at_start_and_again_only_when_the_interval_has_elapsed()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var run = rig.Loop.BeginRun();

        await rig.RoundAsync(run);
        rig.Probe.Count.Should().Be(1);
        rig.Time.Advance(TimeSpan.FromSeconds(29));
        await rig.RoundAsync(run);
        rig.Probe.Count.Should().Be(1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.RoundAsync(run);
        rig.Probe.Count.Should().Be(2);
        await rig.RoundAsync(run);
        rig.Probe.Count.Should().Be(2);
    }

    [Fact]
    public async Task The_interval_runs_from_the_start_of_a_probe_not_its_end()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var run = rig.Loop.BeginRun();
        await rig.RoundAsync(run);
        rig.Time.Advance(TimeSpan.FromSeconds(25));
        await rig.RoundAsync(run);

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.RoundAsync(run);

        rig.Probe.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_target_added_later_is_probed_on_the_next_round_and_a_returning_one_keeps_its_interval()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var run = rig.Loop.BeginRun();
        await rig.RoundAsync(run);
        rig.Time.Advance(TimeSpan.FromSeconds(3));

        rig.Board.SetTargets(Targets((camera, route), (other, otherRoute)), []);
        await rig.RoundAsync(run);
        rig.Probe.Calls.Select(call => call.Route).Should().Equal(route, otherRoute);

        rig.Board.SetTargets(Targets((other, otherRoute)), []);
        await rig.RoundAsync(run);
        rig.Board.SetTargets(Targets((camera, route), (other, otherRoute)), []);
        await rig.RoundAsync(run);
        rig.Probe.Count.Should().Be(2);

        rig.Time.Advance(TimeSpan.FromSeconds(27));
        await rig.RoundAsync(run);
        rig.Probe.Calls.Select(call => call.Route).Should().Equal(route, otherRoute, route);
    }

    [Fact]
    public async Task A_target_without_a_route_is_not_probed()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, null)), []);

        await rig.RoundAsync(rig.Loop.BeginRun());

        rig.Probe.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_probe_still_running_when_it_is_due_again_is_not_started_twice_and_the_next_one_follows_at_once_when_it_finishes()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var release = new TaskCompletionSource<BabyMonitorVerdict?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.Behaviour = (_, _, _) => release.Task;
        var run = rig.Loop.BeginRun();
        rig.Loop.Round(run, CancellationToken.None);
        rig.WaitForCalls(1);
        rig.Time.Advance(TimeSpan.FromSeconds(31));

        rig.Loop.Round(run, CancellationToken.None);
        rig.Probe.Count.Should().Be(1);
        release.SetResult(BabyMonitorVerdict.Ok);
        await run.Settled();
        rig.Loop.Round(run, CancellationToken.None);
        await run.Settled();

        rig.Probe.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_probes_verdict_is_posted_to_the_board()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        rig.Probe.Behaviour = (_, _, _) => Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Failing);

        await rig.RoundAsync(rig.Loop.BeginRun());

        rig.Board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Failing });
    }

    [Fact]
    public async Task A_target_removed_before_its_probe_returns_gets_no_verdict_on_the_board()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var release = new TaskCompletionSource<BabyMonitorVerdict?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.Behaviour = (_, _, _) => release.Task;
        var run = rig.Loop.BeginRun();
        rig.Loop.Round(run, CancellationToken.None);

        rig.Board.SetTargets(Targets(), []);
        release.SetResult(BabyMonitorVerdict.Failing);
        await run.Settled();

        rig.Board.TakeNew().Should().BeEmpty();
    }

    [Fact]
    public async Task A_probe_that_blocks_its_thread_does_not_hold_up_another_cameras_probe_in_the_same_round()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route), (other, otherRoute)), []);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        rig.Probe.Behaviour = (probed, _, _) =>
        {
            if (probed != route) return Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Failing);
            entered.Set(); release.Wait(TestContext.Current.CancellationToken);
            return Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Ok);
        };
        var run = rig.Loop.BeginRun();
        try
        {
            await Task.Run(() => rig.Loop.Round(run, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));

            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            var taken = new Dictionary<Guid, BabyMonitorVerdict>();
            SpinWait.SpinUntil(() => { foreach (var (cam, verdict) in rig.Board.TakeNew()) taken[cam] = verdict; return taken.Count > 0; }, TimeSpan.FromSeconds(5)).Should().BeTrue();
            taken.Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [other] = BabyMonitorVerdict.Failing });
        }
        finally { release.Set(); }
        await run.Settled();
        rig.Board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Ok });
    }

    [Fact]
    public async Task A_probe_that_throws_is_logged_gives_no_verdict_and_the_next_round_probes_again()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var calls = 0;
        rig.Probe.Behaviour = (_, _, _) => ++calls == 1
            ? throw new InvalidOperationException("boom")
            : Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Failing);
        var run = rig.Loop.BeginRun();

        await rig.RoundAsync(run);
        rig.Logger.Warnings.Should().ContainSingle();
        rig.Board.TakeNew().Should().BeEmpty();
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.RoundAsync(run);

        calls.Should().Be(2);
        rig.Board.TakeNew()[camera].Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_probe_that_fails_asynchronously_is_logged_gives_no_verdict_and_the_next_round_probes_again()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var calls = 0;
        rig.Probe.Behaviour = async (_, _, _) => { await Task.Yield(); return ++calls == 1 ? throw new InvalidOperationException("boom") : BabyMonitorVerdict.Failing; };
        var run = rig.Loop.BeginRun();

        await rig.RoundAsync(run);
        rig.Logger.Warnings.Should().ContainSingle();
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.RoundAsync(run);

        calls.Should().Be(2);
        rig.Board.TakeNew()[camera].Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_cancellation_from_inside_a_probe_while_the_loop_is_not_stopping_is_a_logged_failure_and_not_the_end()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var calls = 0;
        rig.Probe.Behaviour = (_, _, _) => ++calls == 1
            ? throw new OperationCanceledException("plugin timeout")
            : Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Failing);
        var run = rig.Loop.BeginRun();

        await rig.RoundAsync(run);
        rig.Logger.Warnings.Should().ContainSingle();
        rig.Board.TakeNew().Should().BeEmpty();
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.RoundAsync(run);

        rig.Board.TakeNew()[camera].Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_verdict_that_arrives_after_the_loop_was_told_to_stop_is_not_recorded()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var release = new TaskCompletionSource<BabyMonitorVerdict?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.Behaviour = (_, _, _) => release.Task;
        using var stop = new CancellationTokenSource();
        var run = rig.Loop.BeginRun();
        rig.Loop.Round(run, stop.Token);

        stop.Cancel();
        release.SetResult(BabyMonitorVerdict.Failing);
        await run.Settled();

        rig.Board.TakeNew().Should().BeEmpty();
        rig.Logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Warmup_ends_exactly_when_the_configured_time_has_passed_since_the_run_started()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var run = rig.Loop.BeginRun();

        for (var second = 0; second <= 210; second += 30)
        {
            await rig.RoundAsync(run);
            rig.Time.Advance(TimeSpan.FromSeconds(30));
        }

        rig.Probe.Calls.Select(call => call.Warmup).Should().Equal(true, true, true, true, true, true, false, false);
    }

    [Fact]
    public async Task A_warmup_of_zero_seconds_is_never_in_effect()
    {
        var rig = new Rig(new BabyMonitorOptions { PictureProbeWarmupSeconds = 0 }); rig.Board.SetTargets(Targets((camera, route)), []);

        await rig.RoundAsync(rig.Loop.BeginRun());

        rig.Probe.Calls.Single().Warmup.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_stamped_as_re_enabled_gets_a_fresh_warmup_while_the_others_keep_theirs()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route), (other, otherRoute)), []);
        var run = rig.Loop.BeginRun();
        for (var second = 0; second <= 150; second += 30)
        {
            await rig.RoundAsync(run);
            rig.Time.Advance(TimeSpan.FromSeconds(30));
        }

        rig.Time.Advance(TimeSpan.FromSeconds(20));
        rig.Board.SetTargets(Targets((camera, route), (other, otherRoute)), [camera]);
        rig.Probe.Calls.Clear();
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        for (var second = 210; second <= 390; second += 30)
        {
            await rig.RoundAsync(run);
            rig.Time.Advance(TimeSpan.FromSeconds(30));
        }

        rig.Probe.Calls.Where(call => call.Route == route).Select(call => call.Warmup).Should().Equal(true, true, true, true, true, true, false);
        rig.Probe.Calls.Where(call => call.Route == otherRoute).Should().NotBeEmpty().And.OnlyContain(call => !call.Warmup);
    }

    [Fact]
    public async Task Stopping_cancels_an_in_flight_probe_and_the_loop_returns_and_a_second_run_starts_a_new_warmup()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var started = new SemaphoreSlim(0);
        CancellationToken seen = default;
        rig.Probe.Behaviour = async (_, _, ct) => { seen = ct; started.Release(); await Task.Delay(Timeout.Infinite, ct); return null; };
        using var firstStop = new CancellationTokenSource();
        var first = rig.Loop.RunAsync(firstStop.Token);
        await started.WaitAsync(TimeSpan.FromSeconds(5)).ShouldBeTrue();

        firstStop.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        seen.IsCancellationRequested.Should().BeTrue();

        rig.Time.Advance(TimeSpan.FromSeconds(500));
        using var secondStop = new CancellationTokenSource();
        var second = rig.Loop.RunAsync(secondStop.Token);
        await started.WaitAsync(TimeSpan.FromSeconds(5)).ShouldBeTrue();
        secondStop.Cancel();
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        rig.Probe.Calls.Select(call => call.Warmup).Should().Equal(true, true);
    }

    [Fact]
    public async Task Stopping_returns_at_once_even_when_a_probe_ignores_its_token()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var started = new SemaphoreSlim(0);
        rig.Probe.Behaviour = (_, _, _) => { started.Release(); return new TaskCompletionSource<BabyMonitorVerdict?>().Task; };
        using var stop = new CancellationTokenSource();
        var run = rig.Loop.RunAsync(stop.Token);
        await started.WaitAsync(TimeSpan.FromSeconds(5)).ShouldBeTrue();

        stop.Cancel();

        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_running_loop_keeps_probing_after_a_probe_threw_a_cancellation_of_its_own()
    {
        var rig = new Rig(); rig.Board.SetTargets(Targets((camera, route)), []);
        var calls = 0; var first = new SemaphoreSlim(0); var second = new SemaphoreSlim(0);
        rig.Probe.Behaviour = (_, _, _) =>
        {
            if (++calls == 1) { first.Release(); throw new OperationCanceledException("plugin timeout"); }
            second.Release();
            return Task.FromResult<BabyMonitorVerdict?>(BabyMonitorVerdict.Failing);
        };
        using var stop = new CancellationTokenSource();
        var run = rig.Loop.RunAsync(stop.Token);
        await first.WaitAsync(TimeSpan.FromSeconds(30)).ShouldBeTrue();

        rig.Time.Advance(TimeSpan.FromSeconds(new BabyMonitorOptions().PictureProbeIntervalSeconds));
        for (var tick = 0; tick < 400 && !await second.WaitAsync(TimeSpan.FromMilliseconds(25)); tick++) rig.Time.Advance(TimeSpan.FromSeconds(1));

        run.IsCompleted.Should().BeFalse();
        calls.Should().BeGreaterThanOrEqualTo(2);
        rig.Logger.Warnings.Should().NotBeEmpty();
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

internal static class BoolAssertionExtensions
{
    public static async Task ShouldBeTrue(this Task<bool> task) => (await task).Should().BeTrue("the awaited event did not happen in time");
}
