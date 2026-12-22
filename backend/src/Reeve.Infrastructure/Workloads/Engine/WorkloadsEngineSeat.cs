using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Engine;

public sealed class WorkloadsEngineSeat : IWorkloadLeaderElection
{
    private CancellationTokenSource? term;

    public void Open() => Interlocked.CompareExchange(ref term, new CancellationTokenSource(), null);

    public Task CloseAsync() => Interlocked.Exchange(ref term, null)?.CancelAsync() ?? Task.CompletedTask;

    public Task<IWorkloadLeadership?> TryAcquireAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IWorkloadLeadership?>(Volatile.Read(ref term) is { } open ? new Leadership(open.Token) : null);

    private sealed class Leadership(CancellationToken lost) : IWorkloadLeadership
    {
        public CancellationToken Lost => lost;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
