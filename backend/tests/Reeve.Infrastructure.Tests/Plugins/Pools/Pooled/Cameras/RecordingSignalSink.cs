using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

internal sealed class RecordingSignalSink : ICameraSignalSink
{
    private readonly object gate = new();
    private readonly List<CameraSignal> raised = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];
    private readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource? Park { get; init; }

    public bool Never { get; init; }

    public Func<CameraSignal, bool>? ThrowOn { get; init; }

    public Task Cancelled => cancelled.Task;

    public IReadOnlyList<CameraSignal> Raised
    {
        get
        {
            lock (gate)
            {
                return raised.ToList();
            }
        }
    }

    public Task WaitForAsync(int count)
    {
        lock (gate)
        {
            if (raised.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((count, signal));
            return signal.Task.GuardedAsync($"{count} signals to reach the inner sink");
        }
    }

    public async ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            raised.Add(signal);
            foreach (var waiter in waiters.Where(waiter => raised.Count >= waiter.Count).ToList())
            {
                waiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }

        if (ThrowOn?.Invoke(signal) == true)
        {
            throw new InvalidOperationException("the viewer failed");
        }

        if (Never)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        }

        if (Park is { } park)
        {
            await park.Task;
        }
    }
}
