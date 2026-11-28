namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public interface IWorkloadPresenceNotifier
{
    ValueTask EmitAsync(WorkloadPresenceEvent presenceEvent, CancellationToken cancellationToken = default);

    IDisposable Subscribe(Func<WorkloadPresenceEvent, CancellationToken, Task> observer);
}
