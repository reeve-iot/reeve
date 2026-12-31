using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Realtime;

public sealed class HubPeers : IDisposable
{
    private readonly IBackendReplicas replicas;
    private readonly Lock gate = new();
    private readonly Dictionary<(string Hub, ReplicaProcess Peer), Statement> statements = [];

    public HubPeers(IBackendReplicas replicas)
    {
        this.replicas = replicas;
        replicas.Changed += ForgetGonePeers;
    }

    public void Hear(HubAudienceChanged change)
    {
        if (change.HeardByStartedAt != replicas.Self.StartedAt)
        {
            return;
        }

        var key = (change.Hub, new ReplicaProcess(change.ReplicaId, change.StartedAt));
        lock (gate)
        {
            if (!statements.TryGetValue(key, out var held) || change.Revision > held.Revision)
            {
                statements[key] = new Statement(change.Revision, change.HasClients);
            }
        }
    }

    public IReadOnlyList<string> Listening(string hub)
    {
        var self = replicas.Self.ReplicaId;
        var active = replicas.Active;
        lock (gate)
        {
            return
            [
                .. from replica in active
                   where replica.ReplicaId != self
                   where !statements.TryGetValue((hub, ReplicaProcess.Of(replica)), out var statement) || statement.HasClients
                   select replica.ReplicaId,
            ];
        }
    }

    public void Dispose() => replicas.Changed -= ForgetGonePeers;

    private void ForgetGonePeers()
    {
        lock (gate)
        {
            foreach (var gone in statements.Keys.Where(key => !key.Peer.IsActiveIn(replicas)).ToList())
            {
                statements.Remove(gone);
            }
        }
    }

    private readonly record struct Statement(long Revision, bool HasClients);
}
