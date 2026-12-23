using Reeve.Application.Telemetry;
using ReeveWorkflow.Core.Hosting;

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
    }

    public void RecordRunImageSize(long bytes) => domainMetrics.RecordWorkflowRunImageSize(bytes);
}
