using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class FakeTimedLease(string resourceId, TimeSpan remaining, bool timed = true) : ITimedConnectionLease
{
    private readonly CancellationTokenSource lost = new();
    private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposals;

    public string ResourceId { get; } = resourceId;

    public TimeSpan Remaining { get; set; } = remaining;

    public bool DisposalFails { get; init; }

    public bool Timed { get; } = timed;

    public TimeSpan RemainingValidity => Remaining;

    public CancellationToken Lost => lost.Token;

    public int Disposals => Volatile.Read(ref disposals);

    public Task Disposed => disposed.Task.WaitAsync(LeaseRig.Guard);

    public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost.IsCancellationRequested);

    public void Lose() => lost.Cancel();

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref disposals);
        await lost.CancelAsync();
        disposed.TrySetResult();
        if (DisposalFails)
        {
            throw new InvalidOperationException("the slot could not be released");
        }
    }
}
