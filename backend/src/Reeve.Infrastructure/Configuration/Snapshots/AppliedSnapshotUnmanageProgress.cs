namespace Reeve.Infrastructure.Configuration.Snapshots;

public sealed class AppliedSnapshotUnmanageProgress
{
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Ended => ended.Task;

    public void MarkEnded() => ended.TrySetResult();
}
