namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaEligibility
{
    private readonly Lock gate = new();
    private volatile bool eligible = true;
    private long fences;
    private TaskCompletionSource nextFence = NewSignal();

    public bool IsEligible => eligible;

    public long Fences
    {
        get
        {
            lock (gate)
            {
                return fences;
            }
        }
    }

    public void Fence()
    {
        TaskCompletionSource fenced;
        lock (gate)
        {
            fences++;
            eligible = false;
            fenced = nextFence;
            nextFence = NewSignal();
        }

        fenced.TrySetResult();
    }

    public bool TryReadmit(long fencesSeen)
    {
        lock (gate)
        {
            if (fences != fencesSeen)
            {
                return false;
            }

            eligible = true;
            return true;
        }
    }

    public Task WaitForFenceAsync(long fencesSeen, CancellationToken cancellationToken)
    {
        Task fenced;
        lock (gate)
        {
            if (fences != fencesSeen)
            {
                return Task.CompletedTask;
            }

            fenced = nextFence.Task;
        }

        return fenced.WaitAsync(cancellationToken);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
