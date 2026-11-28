using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.Automations;

public static class WorkflowSecretBindingAudit
{
    public static async Task WriteAsync(
        IAuditWriter auditWriter, Guid actorUserId, Guid workflowId,
        IReadOnlyList<string> bound, IReadOnlyList<string> dropped, CancellationToken cancellationToken)
    {
        foreach (var reference in dropped)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "secrets.unbind", "Workflow", workflowId, new { reference }), cancellationToken).ConfigureAwait(false);
        }

        foreach (var reference in bound)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "secrets.bind", "Workflow", workflowId, new { reference }), cancellationToken).ConfigureAwait(false);
        }
    }
}
