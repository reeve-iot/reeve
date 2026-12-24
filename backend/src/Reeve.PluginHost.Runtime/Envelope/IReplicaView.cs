namespace Reeve.PluginHost.Envelope;

internal interface IReplicaView
{
    bool Complete { get; }

    IReadOnlyList<HostReplica> Live { get; }

    HostReplica? For(Guid instanceId);
}
