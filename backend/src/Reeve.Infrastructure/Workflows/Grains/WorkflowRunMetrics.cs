using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workflows.Grains;

internal interface IWorkflowRunMetrics
{
    void RunStartedExecuting();

    void RunStoppedExecuting();

    void RunFinished(string status, double durationSeconds);
}

internal sealed class WorkflowRunMetrics(DomainMetrics metrics) : IWorkflowRunMetrics
{
    public void RunStartedExecuting() => metrics.RecordWorkflowExecutionStarted();

    public void RunStoppedExecuting() => metrics.RecordWorkflowExecutionStopped();

    public void RunFinished(string status, double durationSeconds) => metrics.RecordWorkflowExecutionEnded(status, durationSeconds);
}
