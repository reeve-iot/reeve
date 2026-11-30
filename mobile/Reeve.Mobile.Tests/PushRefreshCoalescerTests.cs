using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class PushRefreshCoalescerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static PushRefreshCoalescer Unthrottled(Func<Task> render, Action<string>? log = null) =>
        new(render, log, minimumRenderInterval: TimeSpan.Zero);

    [Fact]
    public async Task A_notification_that_lands_during_a_render_earns_a_render_that_can_see_it()
    {
        using var harness = new RenderHarness();
        var coalescer = Unthrottled(harness.RenderAsync);

        var drain = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue("the first request renders immediately");

        _ = coalescer.Request();

        harness.LetRenderFinish();
        (await harness.WaitForStartAsync()).Should().BeTrue(
            "a notification observed during a render is BEHIND that render's data, so it must produce another one "
            + "— otherwise the launcher sits on mid-burst state until the 15-minute floor fires");

        harness.LetRenderFinish();
        await drain.WaitAsync(Patience);

        harness.RenderCount.Should().Be(2);
    }

    [Fact]
    public async Task A_burst_arriving_during_one_render_collapses_into_exactly_one_more()
    {
        using var harness = new RenderHarness();
        var coalescer = Unthrottled(harness.RenderAsync);

        var drain = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();

        for (var i = 0; i < 12; i++)
        {
            _ = coalescer.Request();
        }

        harness.LetRenderFinish();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await drain.WaitAsync(Patience);

        harness.RenderCount.Should().Be(
            2,
            "coalescing is the point — twelve frames must not buy twelve renders, but they must buy the ONE "
            + "trailing render that has seen all of them");
    }

    [Fact]
    public async Task A_render_that_throws_neither_escapes_nor_abandons_the_work_queued_while_it_ran()
    {
        using var harness = new RenderHarness(failOnRender: 1);
        var logged = new List<string>();
        var coalescer = Unthrottled(harness.RenderAsync, logged.Add);

        var drain = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();

        _ = coalescer.Request();

        harness.LetRenderFinish();
        (await harness.WaitForStartAsync()).Should().BeTrue(
            "one failed render must not strand the queued work — the try/catch belongs INSIDE the drain loop");

        harness.LetRenderFinish();

        var completing = async () => await drain.WaitAsync(Patience);
        await completing.Should().NotThrowAsync(
            "this task is fire-and-forget in production, where an unobserved exception is a process kill");

        harness.RenderCount.Should().Be(2);
        logged.Should().ContainSingle().Which.Should().Contain("boom");
    }

    [Fact]
    public async Task Renders_never_overlap_even_when_requests_arrive_concurrently()
    {
        var inFlight = 0;
        var maxConcurrent = 0;
        var renders = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coalescer = Unthrottled(async () =>
        {
            InterlockedMax(ref maxConcurrent, Interlocked.Increment(ref inFlight));
            Interlocked.Increment(ref renders);
            firstEntered.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            Interlocked.Decrement(ref inFlight);
        });

        var requests = new Task[32];
        try
        {
            Parallel.For(0, requests.Length, i => requests[i] = coalescer.Request());
            (await Task.WhenAny(firstEntered.Task, Task.Delay(Patience))).Should().BeSameAs(firstEntered.Task);

            requests.Count(request => !request.IsCompleted).Should().Be(
                1,
                "only the request that won the Idle to Running transition may hold a drain");
        }
        finally
        {
            gate.TrySetResult();
        }

        await Task.WhenAll(requests).WaitAsync(Patience);

        Volatile.Read(ref maxConcurrent).Should().Be(
            1,
            "two overlapping passes would race each provider's static snapshot cache and could leave the launcher "
            + "holding the OLDER of the two frames");
        Volatile.Read(ref renders).Should().BePositive().And.BeLessThanOrEqualTo(32);
    }

    [Fact]
    public async Task A_request_that_finds_a_render_in_flight_returns_without_waiting_for_it()
    {
        using var harness = new RenderHarness();
        var coalescer = Unthrottled(harness.RenderAsync);

        var drain = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();

        var absorbed = coalescer.Request();
        absorbed.IsCompleted.Should().BeTrue();

        harness.LetRenderFinish();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await drain.WaitAsync(Patience);
    }

    [Fact]
    public async Task Requests_made_while_idle_each_get_their_own_render()
    {
        using var harness = new RenderHarness();
        var coalescer = Unthrottled(harness.RenderAsync);

        for (var i = 0; i < 3; i++)
        {
            var drain = coalescer.Request();
            (await harness.WaitForStartAsync()).Should().BeTrue();
            harness.LetRenderFinish();
            await drain.WaitAsync(Patience);
        }

        harness.RenderCount.Should().Be(3, "coalescing must not swallow notifications that arrive when idle");
    }

    [Fact]
    public void A_coalescer_without_a_render_is_a_programming_error_not_a_silent_no_op()
    {
        var construct = () => new PushRefreshCoalescer(null!);

        construct.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task A_stream_of_changes_on_an_idle_coalescer_still_pays_the_floor_between_renders()
    {
        var clock = new ManualClock();
        var floor = TimeSpan.FromSeconds(30);
        using var harness = new RenderHarness();
        var coalescer = new PushRefreshCoalescer(harness.RenderAsync, minimumRenderInterval: floor, timeProvider: clock);

        var first = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue("nothing has rendered yet, so there is no floor to pay");
        harness.LetRenderFinish();
        await first.WaitAsync(Patience);

        var second = coalescer.Request();

        (await clock.ParkedAsync()).Should().BeTrue("the drain must be WAITING, not dropping the request");
        harness.RenderCount.Should().Be(
            1,
            "a second render inside the floor is one more pair of API round trips and one more launcher IPC pair "
            + "for a plate nobody is looking at — the whole cost the refresh cadence exists to bound");

        clock.Advance(floor);

        (await harness.WaitForStartAsync()).Should().BeTrue(
            "the floor delays the render, it never cancels it — the change must still reach the launcher");
        harness.LetRenderFinish();
        await second.WaitAsync(Patience);

        harness.RenderCount.Should().Be(2);
    }

    [Fact]
    public async Task A_change_that_lands_during_the_floor_is_served_by_the_render_the_floor_ends_in()
    {
        var clock = new ManualClock();
        var floor = TimeSpan.FromSeconds(30);
        using var harness = new RenderHarness();
        var coalescer = new PushRefreshCoalescer(harness.RenderAsync, minimumRenderInterval: floor, timeProvider: clock);

        var first = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await first.WaitAsync(Patience);

        var second = coalescer.Request();
        (await clock.ParkedAsync()).Should().BeTrue();

        _ = coalescer.Request();

        clock.Advance(floor);
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await second.WaitAsync(Patience);

        harness.RenderCount.Should().Be(
            2,
            "the wait happens BEFORE the dirty bit is cleared, so a frame that lands inside it is absorbed by the "
            + "render it is waiting for — clearing first would buy a redundant third render of identical data");
    }

    [Fact]
    public async Task An_isolated_change_on_a_quiet_coalescer_renders_immediately()
    {
        var clock = new ManualClock();
        var floor = TimeSpan.FromSeconds(30);
        using var harness = new RenderHarness();
        var coalescer = new PushRefreshCoalescer(harness.RenderAsync, minimumRenderInterval: floor, timeProvider: clock);

        var first = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await first.WaitAsync(Patience);

        clock.Advance(floor);

        var second = coalescer.Request();

        (await harness.WaitForStartAsync()).Should().BeTrue(
            "the floor is TRAILING-edge: the ordinary case — one device changing after a quiet spell, which "
            + "includes the state change that follows a tap on the widget itself — must reach the launcher at once");
        clock.PendingTimers.Should().Be(0, "a floor that is already satisfied must not even arm a timer");

        harness.LetRenderFinish();
        await second.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_render_that_throws_starts_the_floor_too_rather_than_retrying_in_a_tight_loop()
    {
        var clock = new ManualClock();
        var floor = TimeSpan.FromSeconds(30);
        using var harness = new RenderHarness(failOnRender: 1);
        var logged = new List<string>();
        var coalescer = new PushRefreshCoalescer(
            harness.RenderAsync, logged.Add, minimumRenderInterval: floor, timeProvider: clock);

        var first = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await first.WaitAsync(Patience);
        logged.Should().ContainSingle().Which.Should().Contain("boom");

        _ = coalescer.Request();

        (await clock.ParkedAsync()).Should().BeTrue();
        harness.RenderCount.Should().Be(
            1,
            "a failed render paid for its round trips exactly like a successful one, and a backend that is failing "
            + "is the last one that should be re-hit at the full rate of an unbounded reporter");
    }

    [Fact]
    public async Task The_shipped_default_floor_is_the_one_the_widget_constants_declare()
    {
        var clock = new ManualClock();
        using var harness = new RenderHarness();

        var coalescer = new PushRefreshCoalescer(harness.RenderAsync, timeProvider: clock);

        var first = coalescer.Request();
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
        await first.WaitAsync(Patience);

        _ = coalescer.Request();
        (await clock.ParkedAsync()).Should().BeTrue("the production default must be a real floor, not zero");

        clock.Advance(WidgetRefresh.MinimumPushRenderInterval - TimeSpan.FromTicks(1));
        harness.RenderCount.Should().Be(1, "a tick short of the floor is still inside it");

        clock.Advance(TimeSpan.FromTicks(1));
        (await harness.WaitForStartAsync()).Should().BeTrue();
        harness.LetRenderFinish();
    }

    private static void InterlockedMax(ref int target, int candidate)
    {
        while (true)
        {
            var observed = Volatile.Read(ref target);
            if (candidate <= observed || Interlocked.CompareExchange(ref target, candidate, observed) == observed)
            {
                return;
            }
        }
    }

    private sealed class RenderHarness(int failOnRender = 0) : IDisposable
    {
        private readonly SemaphoreSlim started = new(0);
        private readonly SemaphoreSlim proceed = new(0);
        private int renderCount;

        internal int RenderCount => Volatile.Read(ref renderCount);

        internal async Task RenderAsync()
        {
            var ordinal = Interlocked.Increment(ref renderCount);

            started.Release();
            await proceed.WaitAsync().ConfigureAwait(false);

            if (ordinal == failOnRender)
            {
                throw new InvalidOperationException("boom");
            }
        }

        internal Task<bool> WaitForStartAsync() => started.WaitAsync(Patience);

        internal void LetRenderFinish() => proceed.Release();

        public void Dispose() => proceed.Release(16);
    }

    private sealed class ManualClock : TimeProvider
    {
        private static readonly DateTimeOffset Origin = new(2026, 7, 24, 21, 0, 0, TimeSpan.Zero);

        private readonly object gate = new();
        private readonly List<FakeTimer> timers = [];
        private long ticks;
        private TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        internal int PendingTimers
        {
            get
            {
                lock (gate)
                {
                    return timers.Count(timer => timer.IsArmed);
                }
            }
        }

        public override long GetTimestamp()
        {
            lock (gate)
            {
                return ticks;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return Origin.AddTicks(ticks);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
            }

            timer.Change(dueTime, period);
            Interlocked.Exchange(ref armed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return timer;
        }

        internal async Task<bool> ParkedAsync()
        {
            while (true)
            {
                var next = Volatile.Read(ref armed).Task;
                if (PendingTimers > 0)
                {
                    return true;
                }

                try
                {
                    await next.WaitAsync(Patience);
                }
                catch (TimeoutException)
                {
                    return false;
                }
            }
        }

        internal void Advance(TimeSpan by)
        {
            FakeTimer[] due;
            lock (gate)
            {
                ticks += by.Ticks;
                due = [.. timers.Where(timer => timer.IsDueAt(ticks))];
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class FakeTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            private long? dueAt;

            internal bool IsArmed => dueAt is not null;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero)
                {
                    throw new NotSupportedException("this clock only models the one-shot timers Task.Delay creates");
                }

                lock (owner.gate)
                {
                    dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.ticks + dueTime.Ticks;
                }

                return true;
            }

            internal bool IsDueAt(long now) => dueAt is { } due && due <= now;

            internal void Fire()
            {
                lock (owner.gate)
                {
                    if (dueAt is null)
                    {
                        return;
                    }

                    dueAt = null;
                }

                callback(state);
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    dueAt = null;
                    owner.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
