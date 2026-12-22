using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowAuditSink(
    IAuditWriter auditWriter,
    ILogger<ReeveWorkflowAuditSink> logger) : IWorkflowAuditSink
{
    public const string RefusedAtStart = "run.refused_at_start";

    private const string WorkflowDebugSessionEntityType = "WorkflowDebugSession";
    private const string WorkflowEntityType = "Workflow";

    private static readonly Dictionary<string, (string Action, string EntityType)> Vocabulary = new(StringComparer.Ordinal)
    {
        [WorkflowAuditEventKinds.RunCancelledByDelete] = ("automation.run.cancelled_by_delete", WorkflowEntityType),
        [RefusedAtStart] = ("automation.run.refused_at_start", WorkflowEntityType),
        [WorkflowAuditEventKinds.RunCancelledByUpgrade] = ("automation.run.cancelled_by_upgrade", "WorkflowExecution"),
        [WorkflowAuditEventKinds.ScriptingDenied] = ("workflow.scripting.denied", WorkflowEntityType),
        [WorkflowAuditEventKinds.ExecutionTransitioned] = ("workflow.execution.transitioned", "WorkflowExecution"),
        [WorkflowAuditEventKinds.EndedByRecovery] = ("workflow.execution.ended_by_recovery", "WorkflowExecution"),
        [WorkflowAuditEventKinds.DebugSessionStarted] = ("workflow.debug.session_started", WorkflowEntityType),
        [WorkflowAuditEventKinds.DebugBreakpointSet] = ("workflow.debug.breakpoint_set", WorkflowDebugSessionEntityType),
        [WorkflowAuditEventKinds.DebugStep] = ("workflow.debug.step", WorkflowDebugSessionEntityType),
        [WorkflowAuditEventKinds.DebugResumed] = ("workflow.debug.resumed", WorkflowDebugSessionEntityType),
        [WorkflowAuditEventKinds.DebugKilled] = ("workflow.debug.killed", WorkflowDebugSessionEntityType),
    };

    private static readonly HashSet<string> Unrecorded = new(StringComparer.Ordinal)
    {
        WorkflowAuditEventKinds.RunDropped,
        WorkflowAuditEventKinds.RunSkipped,
        WorkflowAuditEventKinds.RunRestarted,
        WorkflowAuditEventKinds.RunQueued,
        WorkflowAuditEventKinds.ReenteredByRecovery,
        WorkflowAuditEventKinds.ClaimedByRecovery,
        WorkflowAuditEventKinds.ResumedByTrigger,
        WorkflowAuditEventKinds.ResumedByTimeout,
        WorkflowAuditEventKinds.ResumedByPoll,
        WorkflowAuditEventKinds.ResumedByHelperChange,
        WorkflowAuditEventKinds.ResumedBySleep,
        WorkflowAuditEventKinds.ResumedBySubWorkflow,
        WorkflowAuditEventKinds.RetakenByWaker,
    };

    public static IReadOnlyDictionary<string, (string Action, string EntityType)> KnownKinds => Vocabulary;

    public static IReadOnlySet<string> UnrecordedKinds => Unrecorded;

    public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        if (Unrecorded.Contains(auditEvent.Kind))
            return Task.CompletedTask;

        if (!Vocabulary.TryGetValue(auditEvent.Kind, out var mapped))
        {
            logger.LogWarning("Unmapped workflow audit kind {Kind}; writing it under its own name.", auditEvent.Kind);
            mapped = (auditEvent.Kind, WorkflowEntityType);
        }

        return auditWriter.WriteAsync(
            new AuditEntry(
                ActorUserId: auditEvent.ActorId,
                Action: mapped.Action,
                EntityType: mapped.EntityType,
                EntityId: auditEvent.SubjectId,
                Metadata: auditEvent.Data),
            cancellationToken);
    }
}
