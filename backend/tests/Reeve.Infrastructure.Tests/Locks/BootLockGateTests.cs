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
        var first = BootLockGate.RunAsync(locks, "init", Work, logger, time);
        await started.Task.WaitAsync(Bound);
        var second = BootLockGate.RunAsync(locks, "init", Work, logger, time);

        await AdvanceUntilAsync(time, () => locks.Attempts >= 3);
        runs.Should().Be(1, "the second host does not start while the first holds the lock");

        release.SetResult();
        await first.WaitAsync(Bound);
        await AdvanceUntilAsync(time, () => second.IsCompleted);
        await second.WaitAsync(Bound);

        overlap.Should().Be(0);
        runs.Should().Be(2, "the second host runs after the first, and finds the database initialised");
    }

    [Fact]
    public async Task A_host_waits_without_a_limit_logs_every_half_minute_and_never_works_without_the_lock()
    {
        var locks = new SharedBootLocks();
        var holder = await locks.TryAcquireAsync("init");
        var time = new CountingTime();
        var logger = new RecordingLogger();
        var ran = 0;
        var before = locks.Attempts;

        var run = BootLockGate.RunAsync(
            locks, "init", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }, logger, time);
        await AdvanceUntilAsync(time, () => locks.Attempts - before > TimeSpan.FromMinutes(10) / Interval);

        ran.Should().Be(0, "the holder still has the lock after ten minutes");
        run.IsCompleted.Should().BeFalse();
        logger.Count(LogLevel.Information).Should().BeInRange(20, 21, "one line at once and then one every 30 seconds");

        await holder!.DisposeAsync();
        await AdvanceUntilAsync(time, () => run.IsCompleted);
        await run.WaitAsync(Bound);
        ran.Should().Be(1);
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
