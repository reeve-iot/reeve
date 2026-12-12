using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

internal sealed class MutexRig : IAsyncDisposable
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<IClusterMutex> acquired = new();

    public MutexRig(Func<FakeTimeProvider, TimeProvider>? clock = null, ClusterMutexOptions? options = null, ReplicaPhase phase = ReplicaPhase.Serving, ILogger<ClusterMutex>? logger = null)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        Clock = clock?.Invoke(Time) ?? Time;
        Slots = new FakeSlots(Time);
        Phase = new FakePhase(phase);
        Options = options ?? new ClusterMutexOptions();
        Provider = new ClusterMutexProvider(
            Slots, Phase, Clock, Microsoft.Extensions.Options.Options.Create(new ClusterOptions()),
            Microsoft.Extensions.Options.Options.Create(Options), logger ?? NullLogger<ClusterMutex>.Instance);
    }

    public FakeTimeProvider Time { get; }

    public TimeProvider Clock { get; }

    public FakeSlots Slots { get; }

    public FakePhase Phase { get; }

    public ClusterMutexOptions Options { get; }

    public IClusterMutexProvider Provider { get; }

    public static TimeSpan SafetyMargin => new ClusterOptions().SafetyMargin;

    public async Task<IClusterMutex> AcquireAsync(string key = "key")
    {
        var mutex = await TryAcquireAsync(key);
        mutex.Should().NotBeNull($"the key {key} was free");
        acquired.Enqueue(mutex!);
        return mutex!;
    }

    public Task<IClusterMutex?> TryAcquireAsync(string key) => Provider.TryAcquireAsync(key).WaitAsync(Bound);

    public Task AdvanceAsync(TimeSpan by) => Task.Run(() => Time.Advance(by)).WaitAsync(Bound);

    public async Task TickAsync()
    {
        await AdvanceAsync(Options.RenewInterval);
        await Slots.NextRenewAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var mutex in acquired)
        {
            await mutex.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    public static async Task LostAsync(IClusterMutex mutex)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = mutex.Lost.UnsafeRegister(_ => lost.TrySetResult(), null);
        await lost.Task.WaitAsync(Bound);
    }
}

internal sealed class RecordingLogger : ILogger<ClusterMutex>
{
    public ConcurrentQueue<(LogLevel Level, bool HasException)> Entries { get; } = new();

    public ConcurrentQueue<(LogLevel Level, string Message)> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Entries.Enqueue((logLevel, exception is not null));
        Messages.Enqueue((logLevel, formatter(state, exception)));
    }
}

internal sealed class FakePhase(ReplicaPhase initial) : IReplicaPhase
{
    private readonly object gate = new();
    private readonly List<(ReplicaPhase Seen, TaskCompletionSource<ReplicaPhase> Changed)> waits = [];
    private ReplicaPhase current = initial;

    public ReplicaPhase Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    public int Waiting
    {
        get
        {
            lock (gate)
            {
                return waits.Count;
            }
        }
    }

    public void Set(ReplicaPhase to)
    {
        List<TaskCompletionSource<ReplicaPhase>> released;
        lock (gate)
        {
            current = to;
            released = waits.Where(wait => wait.Seen != to).Select(wait => wait.Changed).ToList();
            waits.RemoveAll(wait => wait.Seen != to);
        }

        foreach (var changed in released)
        {
            changed.TrySetResult(to);
        }
    }

    public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default)
    {
        var changed = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (current != seen)
            {
                return Task.FromResult(current);
            }

            waits.Add((seen, changed));
        }

        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(() =>
            {
                lock (gate)
                {
                    waits.RemoveAll(wait => wait.Changed == changed);
                }

                changed.TrySetCanceled(cancellationToken);
            });
        }

        return changed.Task;
    }
}

internal sealed class TicksOnly(FakeTimeProvider inner) : TimeProvider
{
    public override long TimestampFrequency => inner.TimestampFrequency;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        period == Timeout.InfiniteTimeSpan ? new Stalled() : inner.CreateTimer(callback, state, dueTime, period);

    private sealed class Stalled : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FailingTimers(FakeTimeProvider inner) : TimeProvider
{
    public override long TimestampFrequency => inner.TimestampFrequency;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        period == Timeout.InfiniteTimeSpan ? throw new InvalidOperationException("no timer") : inner.CreateTimer(callback, state, dueTime, period);
}

internal static class RigExtensions
{
    public static async Task AssertNoRenewalAsync(this FakeSlots slots)
    {
        (await slots.RenewCameWithinAsync(TimeSpan.FromMilliseconds(250))).Should().BeFalse("nothing renews the slot any more");
    }
}
