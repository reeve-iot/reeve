using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows;

internal sealed record WorkflowAdmissionAuditData(
    WorkflowMode Mode,
    int MaxConcurrentRuns,
    int MaxQueuedRuns,
    string OverflowBehavior,
    string Outcome,
    string Reason);
