using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workflows.Grains;

internal interface IWorkflowRunMetrics
{
    void RunStartedExecuting();

    void RunStoppedExecuting();

    void RunFinished(string status, double durationSeconds);

    void NodeFailed(string blockType, string policy, bool caught, string exceptionType);
}

internal sealed class WorkflowRunMetrics(DomainMetrics metrics) : IWorkflowRunMetrics
{
    public void RunStartedExecuting() => metrics.RecordWorkflowExecutionStarted();

    public void RunStoppedExecuting() => metrics.RecordWorkflowExecutionStopped();

    public void RunFinished(string status, double durationSeconds) => metrics.RecordWorkflowExecutionEnded(status, durationSeconds);

    public void NodeFailed(string blockType, string policy, bool caught, string exceptionType) =>
        metrics.RecordWorkflowNodeError(blockType, policy, caught, exceptionType);
}
