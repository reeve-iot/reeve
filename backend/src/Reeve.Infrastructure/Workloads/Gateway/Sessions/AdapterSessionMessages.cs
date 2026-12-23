using Reeve.Adapters.Protocol;
using Reeve.Domain.Workloads;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

public sealed record ReadAdapterSessions(Guid? WorkloadId);

public sealed record SendAdapterCommand(Guid WorkloadId, AdapterCommand Command, TimeSpan? AwaitResponseFor);

public sealed record CloseAdapterSession(Guid WorkloadId, Guid? SessionId, string Reason, WorkloadSessionDisconnectCause? Cause);
