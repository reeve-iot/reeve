using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadLeaderElection(IClusterMutexProvider mutexes, ISafeModeState safeMode) : IWorkloadLeaderElection
{
    public const string Key = "workloads-engine";

    public async Task<IWorkloadLeadership?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        if (safeMode.IsActive)
        {
            return null;
        }

        var mutex = await mutexes.TryAcquireAsync(Key, cancellationToken).ConfigureAwait(false);
        return mutex is null ? null : new Leadership(mutex);
    }

    private sealed class Leadership : IWorkloadLeadership
    {
        private readonly IClusterMutex mutex;

        public Leadership(IClusterMutex mutex)
        {
            this.mutex = mutex;

            Lost = mutex.Lost;
        }

        public CancellationToken Lost { get; }

        public ValueTask DisposeAsync() => mutex.DisposeAsync();
    }
}
