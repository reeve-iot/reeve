using Reeve.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal sealed class ServingReplicaPhase : IReplicaPhase
{
    public ReplicaPhase Current => ReplicaPhase.Serving;

    public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) =>
        Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => ReplicaPhase.Serving, TaskScheduler.Default);
}
