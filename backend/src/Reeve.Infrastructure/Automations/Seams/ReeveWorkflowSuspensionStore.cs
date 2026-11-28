using Reeve.Application.Automations;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowSuspensionStore(
    IWorkflowSuspensionService suspensions,
    IWorkflowParkedSleepStore parkedSleeps) : IWorkflowSuspensionStore, IWorkflowParkedSleepStore
{
    public Task<bool> HasParkedSleepAsync(Guid workflowId, CancellationToken cancellationToken) =>
        parkedSleeps.HasParkedSleepAsync(workflowId, cancellationToken);

    public Task<IReadOnlyList<WorkflowParkedSleep>> ListParkedSleepsAsync(
        Guid workflowId, CancellationToken cancellationToken) =>
        parkedSleeps.ListParkedSleepsAsync(workflowId, cancellationToken);

    public Task<bool> CancelParkedSleepAsync(Guid suspensionId, CancellationToken cancellationToken) =>
        parkedSleeps.CancelParkedSleepAsync(suspensionId, cancellationToken);

    public Task<bool> HasRunStartedSinceAsync(
        Guid workflowId, Guid exceptExecutionLogId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
        parkedSleeps.HasRunStartedSinceAsync(workflowId, exceptExecutionLogId, sinceUtc, cancellationToken);

    public Task<WorkflowSuspension> SuspendAsync(SuspendRequest request, CancellationToken cancellationToken) =>
        suspensions.SuspendAsync(request, cancellationToken);

    public Task CancelByExecutionAsync(Guid executionLogId, CancellationToken cancellationToken) =>
        suspensions.CancelByExecutionAsync(executionLogId, cancellationToken);

    public void RegisterForResumption(WorkflowSuspension suspension)
    {
    }

    public void TearDownByExecution(Guid executionLogId)
    {
    }
}
