using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowDeleteAuditMetadata
{
    internal const string EventType = "workflow.deleted";
    internal const string Scope = "Workflow";

    internal static object For(Guid workflowId) => new { WorkflowId = workflowId };
}

internal interface IWorkflowDeleteAudit
{
    Task<Guid?> FindDeleterAsync(Guid workflowId, CancellationToken cancellationToken);
    Task WriteCancelledRunsAsync(Guid workflowId, Guid? deletedBy, IReadOnlyList<Guid> runIds);
}

internal sealed class WorkflowDeleteAudit(IServiceScopeFactory scopes, ILogger logger) : IWorkflowDeleteAudit
{
    public async Task<Guid?> FindDeleterAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries.AsNoTracking()
                .Where(entry => entry.EventType == WorkflowDeleteAuditMetadata.EventType
                    && entry.Scope == WorkflowDeleteAuditMetadata.Scope
                    && EF.Functions.JsonContains(entry.MetadataJson!, JsonSerializer.Serialize(WorkflowDeleteAuditMetadata.For(workflowId))))
                .OrderByDescending(entry => entry.CreatedAtUtc)
                .Select(entry => entry.UserId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not find the deleter for deleted workflow {WorkflowId}.", workflowId);
            return null;
        }
    }

    public async Task WriteCancelledRunsAsync(Guid workflowId, Guid? deletedBy, IReadOnlyList<Guid> runIds)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var auditSink = scope.ServiceProvider.GetRequiredService<IWorkflowAuditSink>();
            var cancelledAtUtc = DateTimeOffset.UtcNow;
            foreach (var runId in runIds)
            {
                await auditSink.WriteAsync(new WorkflowAuditEvent(
                    Kind: WorkflowAuditEventKinds.RunCancelledByDelete,
                    ActorId: deletedBy,
                    SubjectId: workflowId,
                    Data: new { workflowId, runId, deletedByUserId = deletedBy, cancelledAtUtc,
                        reason = "workflow_deleted_during_execution" }), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to write automation.run.cancelled_by_delete audit for workflow {WorkflowId} ({RunCount} runs).",
                workflowId, runIds.Count);
        }
    }
}
