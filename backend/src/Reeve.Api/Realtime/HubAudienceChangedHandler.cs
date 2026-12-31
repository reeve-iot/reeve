using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Realtime;

public sealed class HubAudienceChangedHandler(HubPeers peers) : IReplicaRequestHandler<HubAudienceChanged, HubAudienceHeard>
{
    public Task<HubAudienceHeard> HandleAsync(HubAudienceChanged request, CancellationToken ct)
    {
        peers.Hear(request);
        return Task.FromResult(new HubAudienceHeard());
    }
}
