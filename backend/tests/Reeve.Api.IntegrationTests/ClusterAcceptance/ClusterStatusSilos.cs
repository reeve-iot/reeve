using Reeve.Cluster;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class ClusterStatusSilos(IClusterStatus status) : IBackendSilos
{
    public async Task<int> CountActiveAsync(CancellationToken cancellationToken) =>
        (await status.ReadAsync(cancellationToken)).Members.Count(ReplicaRunning.IsRunning);
}
