using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins.Cluster;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorEvaluatorOwnedUnitTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ProbePeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_failed_first_tick_does_not_stop_later_ticks_and_stop_ends_the_loop()
    {
        var state = Substitute.For<IBabyMonitorStateStore>();
        var alive = new SemaphoreSlim(0);
        var count = 0;
        state.MarkAliveAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref count);
            alive.Release();
            return Task.CompletedTask;
        });
        var clock = Substitute.For<IBabyMonitorClock>();
        var reads = 0;
        clock.NowAsync(Arg.Any<CancellationToken>()).Returns(call =>
            Interlocked.Increment(ref reads) == 1
                ? Task.FromException<DateTimeOffset>(new InvalidOperationException("first tick fails"))
                : Task.FromResult(Now));
        var time = new TimerLog();
        var unit = CreateUnit(clock, state, time: time);

        await unit.StartAsync(CancellationToken.None);
        await unit.StartAsync(CancellationToken.None);
        await time.TimerWithDue(Tick).WaitAsync(Patience);
        for (var tick = 0; tick < 2; tick++)
        {
            time.Advance(Tick);
            (await alive.WaitAsync(Patience)).Should().BeTrue("every tick after the failed one marks alive");
        }

        await unit.StopAsync(CancellationToken.None);
        Volatile.Read(ref count).Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Stop_waits_for_inflight_tick_then_allows_restart()
    {
        var state = Substitute.For<IBabyMonitorStateStore>();
        var aliveCount = 0;
        var restartedTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.MarkAliveAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref aliveCount) >= 2) restartedTick.TrySetResult();
            return Task.CompletedTask;
        });
        var clock = Substitute.For<IBabyMonitorClock>();
        var inflightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        clock.NowAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                inflightEntered.TrySetResult();
                await releaseInflight.Task;
            }
            return Now;
        });
        var time = new TimerLog();
        var unit = CreateUnit(clock, state, time: time);
        await unit.StartAsync(CancellationToken.None);
        await time.TimerWithDue(Tick).WaitAsync(Patience);
        time.Advance(Tick);
        await inflightEntered.Task.WaitAsync(Patience);
        using var stopToken = new CancellationTokenSource();
        var stopping = unit.StopAsync(stopToken.Token);
        stopToken.Cancel();
        stopping.IsCompleted.Should().BeFalse();
        releaseInflight.TrySetResult();
        await stopping;

        await unit.StartAsync(CancellationToken.None);
        await restartedTick.Task.WaitAsync(Patience);
        await unit.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Start_runs_the_picture_probe_loop_beside_the_tick_and_stop_cancels_it_and_a_restart_runs_it_again()
    {
        var camera = Guid.NewGuid(); var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Room", camera, new Dictionary<Guid, string>(), Rules(camera));
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [profile]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionList([new(Guid.NewGuid(), Guid.NewGuid(), "phone")], []));
        var motion = Substitute.For<IBabyMonitorMotionReader>();
        motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, BabyMonitorMotionReading> { [camera] = new(true, null) { Route = route } });
        var state = Substitute.For<IBabyMonitorStateStore>();
        state.ReadAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));
        state.TryCommitAsync(profile.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        var ticked = new SemaphoreSlim(0);
        state.MarkAliveAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ => { ticked.Release(); return Task.CompletedTask; });
        var clock = Substitute.For<IBabyMonitorClock>(); clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        var probe = Substitute.For<IBabyMonitorPictureProbe>();
        var probed = new SemaphoreSlim(0); var tokens = new List<CancellationToken>();
        probe.ProbeAsync(route, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            lock (tokens) tokens.Add(call.Arg<CancellationToken>());
            probed.Release();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return (BabyMonitorVerdict?)null;
        });
        var time = new TimerLog();
        var unit = CreateUnit(clock, state, probe, profiles: profiles, sessions: sessions, motion: motion, time: time);

        await StartAndRunAProbeRoundAsync();
        (await probed.WaitAsync(Patience)).Should().BeTrue("the probe loop runs beside the tick");
        await unit.StopAsync(CancellationToken.None);
        lock (tokens) tokens[0].IsCancellationRequested.Should().BeTrue("stop cancels the probe loop's token");

        await StartAndRunAProbeRoundAsync();
        (await probed.WaitAsync(Patience)).Should().BeTrue("a start after a stop runs the probe loop again");
        await unit.StopAsync(CancellationToken.None);

        async Task StartAndRunAProbeRoundAsync()
        {
            ticked = new SemaphoreSlim(0);
            await unit.StartAsync(CancellationToken.None);
            (await ticked.WaitAsync(Patience)).Should().BeTrue("the first tick runs at start");
            await time.TimerWithDue(ProbePeriod).WaitAsync(Patience);
            time.Advance(ProbePeriod);
        }
    }

    [Fact]
    public async Task Start_clears_the_board_left_by_an_earlier_run()
    {
        var camera = Guid.NewGuid(); var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        var board = new BabyMonitorPictureBoard(TimeProvider.System);
        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [camera] = route }, []);
        board.Record(camera, route, BabyMonitorVerdict.Failing);
        var held = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Substitute.For<IBabyMonitorClock>(); clock.NowAsync(Arg.Any<CancellationToken>()).Returns(_ => held.Task);
        var unit = CreateUnit(clock, Substitute.For<IBabyMonitorStateStore>(), board: board);

        await unit.StartAsync(CancellationToken.None);

        board.TakeNew().Should().BeEmpty("the tick is held, so only the start itself can have cleared it");
        board.Targets().Should().BeEmpty();
        held.SetCanceled();
        await unit.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_restart_does_not_reuse_the_route_the_earlier_run_learned()
    {
        var camera = Guid.NewGuid(); var route = new BabyMonitorCameraRoute(Guid.NewGuid(), "cam");
        var profile = new BabyMonitorProfileSnapshot(Guid.NewGuid(), "Room", camera, new Dictionary<Guid, string>(), Rules(camera));
        var profiles = Substitute.For<IBabyMonitorProfileSource>();
        profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, [profile]));
        var sessions = Substitute.For<IBabyMonitorSessionStore>();
        sessions.ListAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorSessionList([new(Guid.NewGuid(), Guid.NewGuid(), "phone")], []));
        var readings = new Dictionary<Guid, BabyMonitorMotionReading> { [camera] = new(true, null) { Route = route } };
        var motion = Substitute.For<IBabyMonitorMotionReader>();
        motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_ => readings);
        var state = Substitute.For<IBabyMonitorStateStore>();
        state.ReadAsync(profile.Id, Arg.Any<CancellationToken>()).Returns(new BabyMonitorStateRead(null, null));
        state.TryCommitAsync(profile.Id, Arg.Any<string?>(), Arg.Any<BabyMonitorStoredState>(), Arg.Any<TimeSpan>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(BabyMonitorCommitOutcome.Committed);
        var clock = Substitute.For<IBabyMonitorClock>(); clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        var board = new BabyMonitorPictureBoard(TimeProvider.System);
        var unit = CreateUnit(clock, state, board: board, profiles: profiles, sessions: sessions, motion: motion);
        await unit.StartAsync(CancellationToken.None);
        SpinWait.SpinUntil(() => board.Targets().TryGetValue(camera, out var target) && target.Route == route, TimeSpan.FromSeconds(5)).Should().BeTrue();
        await unit.StopAsync(CancellationToken.None);

        readings = [];
        await unit.StartAsync(CancellationToken.None);
        SpinWait.SpinUntil(() => board.Targets().ContainsKey(camera), TimeSpan.FromSeconds(5)).Should().BeTrue();
        board.Targets()[camera].Route.Should().BeNull();
        await unit.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_evaluator_ticks_only_while_the_tenure_is_held_and_the_kind_is_reported_meanwhile()
    {
        var state = Substitute.For<IBabyMonitorStateStore>();
        var alive = 0;
        var marked = new SemaphoreSlim(0);
        state.MarkAliveAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref alive);
            marked.Release();
            return Task.CompletedTask;
        });
        var clock = Substitute.For<IBabyMonitorClock>();
        clock.NowAsync(Arg.Any<CancellationToken>()).Returns(Now);
        var time = new TimerLog();
        var camera = Guid.NewGuid();
        var board = new BabyMonitorPictureBoard(time);
        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [camera] = new(Guid.NewGuid(), "cam") }, []);
        var held = new HeldUnitKinds();
        var host = new ReeveUnit<BabyMonitorEvaluatorOwnedUnit>(
            CreateUnit(clock, state, board: board, time: time), held, time, NullLogger<ReeveUnit<BabyMonitorEvaluatorOwnedUnit>>.Instance);
        var context = new TestOwnedContext(BabyMonitorEvaluatorOwnedUnit.Key);
        using var stop = new CancellationTokenSource();

        time.Advance(TimeSpan.FromMinutes(1));
        board.Targets().Should().ContainKey(camera, "nothing starts before the tenure does");
        Volatile.Read(ref alive).Should().Be(0, "nothing ticks before the tenure starts");

        var run = host.OnAcquiredAsync(context, stop.Token);
        (await marked.WaitAsync(Patience)).Should().BeTrue("the evaluator ticks at once when owned");
        await time.TimerWithDue(Tick).WaitAsync(Patience);
        time.Advance(Tick);
        (await marked.WaitAsync(Patience)).Should().BeTrue("the evaluator keeps ticking while owned");
        held.Snapshot().Should().Equal(BabyMonitorEvaluatorOwnedUnit.Key);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(Patience);
        held.Snapshot().Should().BeEmpty();
        var atLoss = Volatile.Read(ref alive);

        time.LiveTimersWithDue(Tick).Should().Be(0, "the loss waits for the evaluator loop to end");
        time.LiveTimersWithDue(ProbePeriod).Should().Be(0, "the loss waits for the probe loop to end");
        time.Advance(TimeSpan.FromMinutes(1));
        Volatile.Read(ref alive).Should().Be(atLoss, "no tick runs after the tenure was lost");
    }

    private static BabyMonitorRules Rules(Guid camera) => new(Guid.NewGuid(), 1, camera, new HashSet<string>(["crying"], StringComparer.OrdinalIgnoreCase), 1, TimeSpan.Zero, .5, false, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), null);

    private static BabyMonitorEvaluatorOwnedUnit CreateUnit(IBabyMonitorClock clock, IBabyMonitorStateStore state, IBabyMonitorPictureProbe? probe = null,
        BabyMonitorPictureBoard? board = null, IBabyMonitorProfileSource? profiles = null, IBabyMonitorSessionStore? sessions = null, IBabyMonitorMotionReader? motion = null,
        TimeProvider? time = null)
    {
        time ??= new FakeTimeProvider(Now);
        board ??= new BabyMonitorPictureBoard(time);
        if (profiles is null)
        {
            profiles = Substitute.For<IBabyMonitorProfileSource>();
            profiles.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorHousehold(true, []));
        }
        sessions ??= Substitute.For<IBabyMonitorSessionStore>();
        var stream = Substitute.For<IBabyMonitorStream>();
        if (motion is null)
        {
            motion = Substitute.For<IBabyMonitorMotionReader>();
            motion.ReadAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<Guid, BabyMonitorMotionReading>());
        }
        var dispatcher = Substitute.For<IBabyMonitorDispatcher>();
        var options = Options.Create(new BabyMonitorOptions { EvaluatorTickMilliseconds = (int)Tick.TotalMilliseconds });
        var evaluator = new BabyMonitorEvaluator(clock, profiles, sessions, state, stream, motion, dispatcher,
            options, NullLogger<BabyMonitorEvaluator>.Instance, time, board);
        var probes = new BabyMonitorPictureProbeLoop(board, probe ?? Substitute.For<IBabyMonitorPictureProbe>(), options, time,
            NullLogger<BabyMonitorPictureProbeLoop>.Instance);
        return new(evaluator, probes, board, options, NullLogger<BabyMonitorEvaluatorOwnedUnit>.Instance, time);
    }
}
