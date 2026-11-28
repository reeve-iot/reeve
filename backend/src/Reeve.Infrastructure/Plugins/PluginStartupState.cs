using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

public sealed record OverdueStart(Guid InstanceId, string PluginTypeId, TimeSpan Waited);

public sealed class PluginStartupState
{
    private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Guid, OverdueStart> overdue = new();
    private int settleWaiters;

    public bool IsSettled => settled.Task.IsCompleted;

    public void MarkSettled() => settled.TrySetResult();

    public async Task WaitSettledAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref settleWaiters);
        try
        {
            await settled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref settleWaiters);
        }
    }

    internal int SettleWaiters => Volatile.Read(ref settleWaiters);

    public void AddOverdueStart(OverdueStart start) => overdue[start.InstanceId] = start;

    public void RemoveOverdueStart(Guid instanceId) => overdue.TryRemove(instanceId, out _);

    public IReadOnlyList<OverdueStart> OverdueStarts() => overdue.Values.OrderBy(start => start.InstanceId).ToArray();
}
