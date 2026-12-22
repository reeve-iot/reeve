using Orleans.Runtime;
using Orleans.Runtime.Services;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed class ReplicaLinkClient(IServiceProvider silo) : GrainServiceClient<IReplicaLinkService>(silo)
{
    public IReplicaLinkService For(SiloAddress replica) => GetGrainService(replica);
}
