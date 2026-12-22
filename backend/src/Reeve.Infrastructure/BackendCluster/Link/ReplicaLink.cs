using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed class ReplicaLink
{
    private volatile ReplicaLinkClient? client;

    public event Action<string, string>? Received;

    public void Open(ReplicaLinkClient opened) => client = opened;

    public IReplicaLinkService To(SiloAddress replica) =>
        client?.For(replica) ?? throw new InvalidOperationException("This replica has no silo in the backend cluster yet.");

    public void Receive(string channel, string json) => Received?.Invoke(channel, json);
}
