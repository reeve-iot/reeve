using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationWorkerOverlapTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly string _databaseName = Guid.NewGuid().ToString("N");
    private readonly MutableState _state = new();
    private readonly MutableClock _clock = new(Now);
    private readonly Guid _helperId = Guid.NewGuid();
    private readonly Guid _otherId = Guid.NewGuid();
    private ServiceProvider _services = null!;
    private HelperEvaluationWorker _worker = null!;

    public async ValueTask InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .AddSingleton<IHelperResolver>(_state)
            .BuildServiceProvider();
        await using (var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options))
        {
            db.Helpers.AddRange(NewHelper(_helperId, "first"), NewHelper(_otherId, "second"));
            await db.SaveChangesAsync();
        }

        _worker = new HelperEvaluationWorker(
            Substitute.For<IHelperEvaluationQueue>(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            _clock,
            Options.Create(new HelpersOptions()),
            new InlineConfigActionRunner(),
            HelperWorkerTestGraphs.Empty(_clock, Substitute.For<IHelperEvaluationQueue>()),
            new ServingReplicaPhase(),
            new HelperTypedTreeCache(), HomeConfigs.Default, NullLogger<HelperEvaluationWorker>.Instance);
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();


    [Fact]
    public async Task A_request_arriving_mid_evaluation_leaves_the_helper_on_the_newest_state_and_never_overlaps()
    {
        _state.Value = 1;
        var reached = NewSignal();
        var release = NewSignal();
        var concurrent = 0;
        var peak = 0;
        var held = false;
        _worker.AfterEvaluationForTest = async _ =>
        {
            peak = Math.Max(peak, Interlocked.Increment(ref concurrent));
            try
            {
                if (held)
                    return;
                held = true;
                reached.SetResult();
                await release.Task;
            }
            finally
            {
                Interlocked.Decrement(ref concurrent);
            }
        };

        var older = _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None);
        await reached.Task.WaitAsync(Bound);
        _state.Value = 2;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        release.SetResult();
        await older.WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("2", "the evaluation that read the older state must not write it over the newer one");
        peak.Should().Be(1, "two evaluations of one helper never run at once");
    }

    [Fact]
    public async Task Requests_arriving_during_every_pass_each_cause_another_pass_on_fresh_state()
    {
        _state.Value = 1;
        var reached = new[] { NewSignal(), NewSignal(), NewSignal() };
        var release = new[] { NewSignal(), NewSignal(), NewSignal() };
        var pass = -1;
        _worker.AfterEvaluationForTest = async _ =>
        {
            var index = Interlocked.Increment(ref pass);
            reached[index].SetResult();
            await release[index].Task;
        };

        var run = _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None);
        await reached[0].Task.WaitAsync(Bound);
        _state.Value = 2;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        _state.Value = 3;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        release[0].SetResult();

        await reached[1].Task.WaitAsync(Bound);
        _state.Value = 4;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        release[1].SetResult();

        await reached[2].Task.WaitAsync(Bound);
        release[2].SetResult();
        await run.WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("4");
        _worker.GetEvaluationsForHelper(_helperId).Should().Be(3, "three requests during the first pass share one repeat");

        _state.Value = 5;
        _worker.AfterEvaluationForTest = null;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        (await StoredValueAsync(_helperId)).Should().Be("5", "a finished run leaves nothing behind to swallow the next request");
    }

    [Fact]
    public async Task A_running_evaluation_does_not_hold_up_another_helper()
    {
        _state.Value = 1;
        var reached = NewSignal();
        var release = NewSignal();
        _worker.AfterEvaluationForTest = async id =>
        {
            if (id != _helperId)
                return;
            reached.SetResult();
            await release.Task;
        };

        var held = _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None);
        await reached.Task.WaitAsync(Bound);
        await _worker.ProcessRequestForTestAsync(Request(_otherId), CancellationToken.None).WaitAsync(Bound);

        (await StoredValueAsync(_otherId)).Should().Be("1");
        release.SetResult();
        await held.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_failed_pass_still_runs_the_repeat_a_mid_evaluation_request_asked_for()
    {
        _state.Value = 1;
        var reached = NewSignal();
        var release = NewSignal();
        var failed = false;
        _worker.AfterEvaluationForTest = async _ =>
        {
            if (failed)
                return;
            failed = true;
            reached.SetResult();
            await release.Task;
            throw new InvalidOperationException("database unavailable");
        };

        var run = _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None);
        await reached.Task.WaitAsync(Bound);
        _state.Value = 2;
        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        release.SetResult();
        await run.WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("2");
    }

    [Fact]
    public async Task A_request_arriving_mid_evaluation_is_not_lost_to_the_debounce()
    {
        await SetDebounceAsync(_helperId, 100);
        _state.Value = 1;
        var reached = NewSignal();
        var release = NewSignal();
        var held = false;
        _worker.AfterEvaluationForTest = async _ =>
        {
            if (held)
                return;
            held = true;
            reached.SetResult();
            await release.Task;
        };
        var windowEnds = NewSignal();
        TimeSpan? waited = null;
        _worker.DelayForTest = async (delay, _) =>
        {
            waited = delay;
            await windowEnds.Task;
        };

        var first = _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None);
        await reached.Task.WaitAsync(Bound);
        _state.Value = 2;
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 20), CancellationToken.None).WaitAsync(Bound);
        release.SetResult();
        await first.WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("1", "the second request is inside the window, so it waits for the window to end");
        windowEnds.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("2", "a request that arrives while a pass runs is evaluated once the window ends");
        waited.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task Requests_inside_the_debounce_window_share_one_evaluation_at_its_end()
    {
        await SetDebounceAsync(_helperId, 100);
        _state.Value = 1;
        var windowEnds = NewSignal();
        _worker.DelayForTest = async (_, _) => await windowEnds.Task;

        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        _state.Value = 2;
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 10), CancellationToken.None).WaitAsync(Bound);
        _state.Value = 3;
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 20), CancellationToken.None).WaitAsync(Bound);
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 30), CancellationToken.None).WaitAsync(Bound);

        _worker.GetEvaluationsForHelper(_helperId).Should().Be(1, "nothing but the first request has been evaluated while the window is open");
        windowEnds.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);

        (await StoredValueAsync(_helperId)).Should().Be("3");
        _worker.GetEvaluationsForHelper(_helperId).Should().Be(2, "three requests inside the window cost one evaluation, not three");
    }

    [Fact]
    public async Task A_request_during_the_trailing_wait_preserves_the_rate_cap()
    {
        await SetDebounceAsync(_helperId, 100);
        _state.Value = 1;
        var firstWaitStarted = NewSignal();
        var firstWait = NewSignal();
        var secondWaitStarted = NewSignal();
        var secondWait = NewSignal();
        TimeSpan? nextDelay = null;
        var waitCount = 0;
        _worker.DelayForTest = async (delay, _) =>
        {
            if (Interlocked.Increment(ref waitCount) == 1)
            {
                firstWaitStarted.SetResult();
                await firstWait.Task;
            }
            else
            {
                nextDelay = delay;
                secondWaitStarted.SetResult();
                await secondWait.Task;
            }
        };

        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 20), CancellationToken.None).WaitAsync(Bound);
        await firstWaitStarted.Task.WaitAsync(Bound);
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 70), CancellationToken.None).WaitAsync(Bound);
        _clock.UtcNow = Now.AddMilliseconds(100);
        firstWait.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);

        await _worker.ProcessRequestForTestAsync(Request(_helperId, 110), CancellationToken.None).WaitAsync(Bound);
        await secondWaitStarted.Task.WaitAsync(Bound);
        nextDelay.Should().Be(TimeSpan.FromMilliseconds(100),
            "the request received during the wait must retain the window-end watermark through the trailing pass");
        secondWait.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);
    }

    [Fact]
    public async Task Debounce_wait_uses_remaining_time_from_the_current_clock()
    {
        await SetDebounceAsync(_helperId, 100);
        var waitStarted = NewSignal();
        var release = NewSignal();
        TimeSpan? delay = null;
        _worker.DelayForTest = async (value, _) =>
        {
            delay = value;
            waitStarted.SetResult();
            await release.Task;
        };

        await _worker.ProcessRequestForTestAsync(Request(_helperId), CancellationToken.None).WaitAsync(Bound);
        _clock.UtcNow = Now.AddMilliseconds(30);
        await _worker.ProcessRequestForTestAsync(Request(_helperId, 20), CancellationToken.None).WaitAsync(Bound);
        await waitStarted.Task.WaitAsync(Bound);

        delay.Should().Be(TimeSpan.FromMilliseconds(70), "30 ms of the 100 ms window has elapsed");
        release.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);
    }

    [Fact]
    public async Task Trailing_passes_are_bounded_by_worker_parallelism()
    {
        const int helperCount = 12;
        var ids = Enumerable.Range(0, helperCount).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(_databaseName).Options))
        {
            foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            {
                var helper = NewHelper(id, $"fan{index}");
                helper.SetExpression("${helper.source}", 100, Now);
                db.Helpers.Add(helper);
            }
            await db.SaveChangesAsync();
        }

        _state.Value = 1;
        foreach (var id in ids)
            await _worker.ProcessRequestForTestAsync(Request(id), CancellationToken.None).WaitAsync(Bound);

        var windowEnds = NewSignal();
        _worker.DelayForTest = async (_, _) => await windowEnds.Task;
        _state.Value = 2;
        foreach (var id in ids)
            await _worker.ProcessRequestForTestAsync(Request(id, 20), CancellationToken.None).WaitAsync(Bound);

        var releasePasses = NewSignal();
        var peakReached = NewSignal();
        var concurrent = 0;
        var peak = 0;
        _worker.AfterEvaluationForTest = async _ =>
        {
            var active = Interlocked.Increment(ref concurrent);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < active && Interlocked.CompareExchange(ref peak, active, seen) != seen) { }
            if (active == new HelpersOptions().WorkerMaxParallel)
                peakReached.TrySetResult();
            try
            {
                await releasePasses.Task;
            }
            finally
            {
                Interlocked.Decrement(ref concurrent);
            }
        };

        windowEnds.SetResult();
        await peakReached.Task.WaitAsync(Bound);
        releasePasses.SetResult();
        await _worker.WhenTrailingIdleForTest().WaitAsync(Bound);

        peak.Should().BeLessThanOrEqualTo(new HelpersOptions().WorkerMaxParallel);
        foreach (var id in ids)
            (await StoredValueAsync(id)).Should().Be("2");
    }

    private async Task SetDebounceAsync(Guid helperId, int debounceMs)
    {
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);
        var helper = await db.Helpers.SingleAsync(h => h.Id == helperId);
        helper.SetExpression("${helper.source}", debounceMs, Now);
        await db.SaveChangesAsync();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class MutableClock(DateTimeOffset utcNow) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }

    private static HelperEvaluationRequest Request(Guid helperId, int offsetMs = 0)
        => new(helperId, HelperTriggerSource.Device, Now.AddMilliseconds(offsetMs));

    private static Helper NewHelper(Guid id, string name)
    {
        var helper = new Helper(id, HelperType.ExpressionDerived, name, name, "null", "{}", null, Guid.NewGuid(), Now, resultType: "Number");
        helper.SetExpression("${helper.source}", 0, Now);
        return helper;
    }

    private async Task<string> StoredValueAsync(Guid helperId)
    {
        await using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);
        return (await db.Helpers.AsNoTracking().SingleAsync(h => h.Id == helperId)).ValueJson;
    }

    private sealed class MutableState : IHelperResolver
    {
        public volatile int Value;

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)(double)Value));
    }
}
