using Orleans;
using Orleans.Services;

namespace Reeve.Infrastructure.BackendCluster.Link;

[Alias("reeve.IReplicaLinkService")]
internal interface IReplicaLinkService : IGrainService
{
    [Alias("Deliver")]
    Task Deliver(string channel, string json);

    [ResponseTimeout("00:10:00")]
    [Alias("Ask")]
    Task<string?> Ask(string request, string json);
}
