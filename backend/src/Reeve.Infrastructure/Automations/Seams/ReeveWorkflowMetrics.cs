using Reeve.Application.Telemetry;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowMetrics(DomainMetrics domainMetrics) : IWorkflowMetrics
{
    public void RecordExecutionStarted() => domainMetrics.RecordWorkflowExecutionStarted();

    public void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null)
        => domainMetrics.RecordWorkflowExecutionCompleted(status, durationSeconds, triggerType);

    public void RecordNodeError(string blockType, string policy, bool caught, string exceptionType)
        => domainMetrics.RecordWorkflowNodeError(blockType, policy, caught, exceptionType);

    public void RecordSupersession(Guid workflowId, string mode, string outcome)
        => domainMetrics.RecordWorkflowSupersession(workflowId, mode, outcome);

    public void RecordDebugSession(string outcome) => domainMetrics.RecordWorkflowDebugSession(outcome);

    public void RecordDebugPauseDuration(double durationSeconds)
        => domainMetrics.RecordWorkflowDebugPauseDuration(durationSeconds);

    public void RecordSuspensionStarted(string kind)
    {
    }

    public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds)
    {
        if (KindLabel(kind) is not { } label)
        {
            return;
        }

        domainMetrics.RecordSuspensionResolved(label, outcome, durationSeconds);
    }

    public void RecordRunImageSize(long bytes) => domainMetrics.RecordWorkflowRunImageSize(bytes);

    public void RecordRecoveryClaim(int rows) => domainMetrics.RecordWorkflowRecoveryClaim(rows);

    public void RecordRecoveryEnding(string reason)
    {
        if (RecoveryEndingLabel(reason) is not { } label)
        {
            return;
        }

        domainMetrics.RecordWorkflowRecoveryEnding(label);
    }

    private static string? RecoveryEndingLabel(string reason) => reason switch
    {
        WorkflowRecoveryEndingReasons.DispatchedByAnotherRun => DomainMetrics.RecoveryEndingReasonLabel.DispatchedByAnotherRun,
        WorkflowRecoveryEndingReasons.NotIdempotent => DomainMetrics.RecoveryEndingReasonLabel.NotIdempotent,
        WorkflowRecoveryEndingReasons.RefusedAtReentry => DomainMetrics.RecoveryEndingReasonLabel.RefusedAtReentry,
        WorkflowRecoveryEndingReasons.Replayed => DomainMetrics.RecoveryEndingReasonLabel.Replayed,
        WorkflowRecoveryEndingReasons.ResumeFailed => DomainMetrics.RecoveryEndingReasonLabel.ResumeFailed,
        WorkflowRecoveryEndingReasons.NotAdmitted => DomainMetrics.RecoveryEndingReasonLabel.NotAdmitted,
        WorkflowRecoveryEndingReasons.ResumeValueInvalid => DomainMetrics.RecoveryEndingReasonLabel.ResumeValueInvalid,
        _ => null
    };

    public void RecordSuspensionWake(string outcome)
    {
        if (WakeOutcomeLabel(outcome) is not { } label)
        {
            return;
        }

        domainMetrics.RecordSuspensionWake(label);
    }

    private static string? WakeOutcomeLabel(string outcome) => outcome switch
    {
        WorkflowSuspensionWakeOutcomes.Taken => DomainMetrics.SuspensionWakeOutcomeLabel.Taken,
        WorkflowSuspensionWakeOutcomes.NotReady => DomainMetrics.SuspensionWakeOutcomeLabel.NotReady,
        WorkflowSuspensionWakeOutcomes.NotMine => DomainMetrics.SuspensionWakeOutcomeLabel.NotMine,
        WorkflowSuspensionWakeOutcomes.Lost => DomainMetrics.SuspensionWakeOutcomeLabel.Lost,
        WorkflowSuspensionWakeOutcomes.Held => DomainMetrics.SuspensionWakeOutcomeLabel.Held,
        WorkflowSuspensionWakeOutcomes.Dropped => DomainMetrics.SuspensionWakeOutcomeLabel.Dropped,
        WorkflowSuspensionWakeOutcomes.Failed => DomainMetrics.SuspensionWakeOutcomeLabel.Failed,
        _ => null
    };

    private static string? KindLabel(string kind) =>
        Enum.TryParse<WorkflowSuspensionKind>(kind, out var parsed) ? DomainMetrics.SuspensionKindLabel.Of(parsed) : null;
}
