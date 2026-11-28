using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed record WorkloadPresenceEntry(
    Guid InstanceId,
    string ReplicaId,
    Guid SessionId,
    string SpecHash,
    string AppVersion,
    string? ApiSchema,
    string ProtocolVersion,
    string ProtocolMinSupported,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset LastHeartbeatUtc,
    int HeartbeatSeconds,
    DateTimeOffset? TokenExpiresAtUtc = null)
{
    public WorkloadSessionInfo ToSessionInfo() => new(
        InstanceId,
        SessionId,
        SpecHash,
        new ProtocolRange(ProtocolVersion, ProtocolMinSupported),
        AppVersion,
        ApiSchema,
        ConnectedAtUtc,
        LastHeartbeatUtc,
        TokenExpiresAtUtc);

    public static WorkloadPresenceEntry FromHandle(IWorkloadSessionHandle handle, string replicaId, int heartbeatSeconds)
    {
        var info = handle.Info;
        return new WorkloadPresenceEntry(
            handle.InstanceId,
            replicaId,
            handle.SessionId,
            info.SpecHash,
            info.AppVersion,
            info.ApiSchema,
            info.Protocol.Version,
            info.Protocol.MinSupported,
            info.ConnectedAtUtc,
            info.LastActivityUtc,
            heartbeatSeconds,
            info.TokenExpiresAtUtc);
}
}
