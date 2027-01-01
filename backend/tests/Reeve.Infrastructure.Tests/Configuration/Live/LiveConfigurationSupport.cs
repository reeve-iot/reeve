using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

internal static class Signals
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    public static Task<T> NextAsync<T>(this Channel<T> channel) => channel.Reader.ReadAsync().AsTask().WaitAsync(HangGuard);

    public static Task Guarded(this Task task) => task.WaitAsync(HangGuard);
}

internal sealed record Numbers(int[] Values);

internal sealed class ScriptedLoads
{
    private readonly Channel<TaskCompletionSource<int[]>> calls = Channel.CreateUnbounded<TaskCompletionSource<int[]>>();

    public int Started;

    public List<IReadOnlySet<Type>?> Asked { get; } = [];

    public Task<int[]> LoadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken)
    {
        Asked.Add(changed);
        Interlocked.Increment(ref Started);
        var call = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        calls.Writer.TryWrite(call);
        return call.Task.WaitAsync(cancellationToken);
    }

    public Task<TaskCompletionSource<int[]>> NextAsync() => calls.NextAsync();

    public ConfigSnapshot<int[], Numbers> Snapshot(ConfigGroup group, TimeProvider time) => new(
        group, LoadAsync, (rows, _) => new Numbers(rows), time, NullLogger<ConfigSnapshot<int[], Numbers>>.Instance);
}

internal sealed class ObservedTime : FakeTimeProvider
{
    private readonly Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        timers.Writer.TryWrite(dueTime);
        return timer;
    }

    public async Task TimerStartedAsync(TimeSpan dueTime)
    {
        while (await timers.NextAsync() != dueTime)
        {
        }
    }
}
