using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadAuditSink : IWorkloadAuditSink
{
    private readonly IAuditWriter auditWriter;

    public WorkloadAuditSink(IAuditWriter auditWriter) => this.auditWriter = auditWriter;

    public Task WriteAsync(WorkloadAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return auditWriter.WriteAsync(
            new AuditEntry(entry.ActorUserId, entry.Action, entry.EntityType, entry.EntityId, entry.Metadata),
            cancellationToken);
    }
}
