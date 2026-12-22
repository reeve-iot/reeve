using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

public sealed record AdapterSessionList(
    string ReplicaId, DateTimeOffset StartedAt, long Version, IReadOnlyList<WorkloadSessionInfo> Sessions, Guid? OpenedSessionId);

public sealed record AskAdapterSessions;

public sealed record SendAdapterCommand(Guid WorkloadId, AdapterCommand Command, TimeSpan? AwaitResponseFor);

public sealed record WorkloadSessionTerminateNudge(Guid InstanceId, string Reason);
