namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaEligibility
{
    private readonly object gate = new();
    private volatile bool eligible = true;
    private long fences;
    private CancellationTokenSource period = new();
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

    public CancellationToken EligibleToken
    {
        get
        {
            lock (gate)
            {
                return period.Token;
            }
        }
    }

    public void Fence()
    {
        CancellationTokenSource? ended = null;
        TaskCompletionSource fenced;
        lock (gate)
        {
            fences++;
            if (eligible)
            {
                eligible = false;
                ended = period;
            }

            fenced = nextFence;
            nextFence = NewSignal();
        }

        fenced.TrySetResult();

        _ = ended?.CancelAsync();
    }

    public bool TryReadmit(long fencesSeen)
    {
        lock (gate)
        {
            if (fences != fencesSeen)
            {
                return false;
            }

            if (!eligible)
            {
                period = new CancellationTokenSource();
                eligible = true;
            }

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
