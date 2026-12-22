using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed class ReplicaLinkService(
    GrainId id,
    Silo silo,
    ILoggerFactory loggers,
    ReplicaLinkClient client,
    ReplicaLink link,
    BackendReplicas replicas,
    ILocalSiloDetails own,
    ReplicaRequestHandlers handlers) : GrainService(id, silo, loggers), IReplicaLinkService
{
    public override Task Init(IServiceProvider serviceProvider)
    {
        replicas.Identify(own.SiloAddress);
        return base.Init(serviceProvider);
    }

    public override Task Start()
    {
        link.Open(client);
        return base.Start();
    }

    public Task Deliver(string channel, string json)
    {
        link.Receive(channel, json);
        return Task.CompletedTask;
    }

    public Task<string?> Ask(string request, string json) => handlers.AnswerAsync(request, json);
}
