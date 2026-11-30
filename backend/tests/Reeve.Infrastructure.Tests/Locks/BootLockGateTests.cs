using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Xunit;

namespace Reeve.Infrastructure.Tests.Locks;

public sealed class BootLockGateTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task Two_hosts_booting_together_never_initialise_at_the_same_time()
    {
        var locks = new SharedBootLocks();
        var time = new CountingTime();
        var running = 0;
        var overlap = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;

        async Task Work()
        {
            Interlocked.Increment(ref runs);
            if (Interlocked.Increment(ref running) > 1)
            {
                Interlocked.Increment(ref overlap);
            }

            started.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref running);
        }

        var logger = new RecordingLogger();
        var first = BootLockGate.RunAsync(locks, "init", Work, logger, time, interval: Interval);
        await started.Task.WaitAsync(Bound);
        var second = BootLockGate.RunAsync(locks, "init", Work, logger, time, interval: Interval);

        await AdvanceUntilAsync(time, () => locks.Attempts >= 3);
        runs.Should().Be(1, "the second host does not start while the first holds the lock");

        release.SetResult();
        await first.WaitAsync(Bound);
        await AdvanceUntilAsync(time, () => second.IsCompleted);
        await second.WaitAsync(Bound);

        overlap.Should().Be(0);
        runs.Should().Be(2, "the second host runs after the first, and finds the database initialised");
        logger.Count(LogLevel.Warning).Should().Be(0, "a host that got the lock within the bound runs guarded");
    }

    [Fact]
    public async Task A_host_that_cannot_get_the_lock_within_the_bound_runs_unguarded_and_warns()
    {
        var locks = new SharedBootLocks();
        await using var holder = await locks.TryAcquireAsync("init");
        var time = new CountingTime();
        var logger = new RecordingLogger();
        var ran = 0;
        var before = locks.Attempts;

        var run = BootLockGate.RunAsync(
            locks, "init", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }, logger, time, attempts: 3, interval: Interval);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await WaitForAsync(() => locks.Attempts - before >= attempt + 1 && time.Timers >= attempt + 1);
            time.Advance(Interval);
        }

        await run.WaitAsync(Bound);

        (locks.Attempts - before).Should().Be(3, "the bound is three attempts");
        ran.Should().Be(1, "after the bound the initialiser runs once, unguarded");
        logger.Count(LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task The_lock_is_released_when_the_work_throws()
    {
        var locks = new SharedBootLocks();

        var act = () => BootLockGate.RunAsync(
            locks, "init", () => throw new InvalidOperationException("migration failed"), new RecordingLogger(), new FakeTimeProvider());

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await locks.TryAcquireAsync("init")).Should().NotBeNull("a failed boot does not strand the lock for the next replica");
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static async Task AdvanceUntilAsync(CountingTime time, Func<bool> condition)
    {
        while (!condition())
        {
            var timers = time.Timers;
            time.Advance(Interval);
            await Spin.UntilAsync(() => condition() || time.Timers > timers, Bound);
        }
    }

    private static Task WaitForAsync(Func<bool> condition) => Spin.UntilAsync(condition, Bound);

    private sealed class SharedBootLocks : IBootLockProvider
    {
        private readonly object gate = new();
        private readonly HashSet<string> held = [];
        private int attempts;

        public int Attempts => Volatile.Read(ref attempts);

        public Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref attempts);
            lock (gate)
            {
                return Task.FromResult<IAsyncDisposable?>(held.Add(name) ? new Held(this, name) : null);
            }
        }

        private sealed class Held(SharedBootLocks owner, string name) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                lock (owner.gate)
                {
                    owner.held.Remove(name);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<LogLevel> levels = new();

        public int Count(LogLevel level) => levels.Count(l => l == level);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            levels.Enqueue(logLevel);
    }
}
