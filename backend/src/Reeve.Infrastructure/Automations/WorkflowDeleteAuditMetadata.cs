namespace Reeve.Infrastructure.Automations;

internal static class WorkflowDeleteAuditMetadata
{
    internal const string EventType = "workflow.deleted";
    internal const string Scope = "Workflow";

    internal static object For(Guid workflowId) => new { WorkflowId = workflowId };
}
