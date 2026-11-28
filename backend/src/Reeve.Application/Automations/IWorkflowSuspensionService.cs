using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Application.Automations;

public interface IWorkflowSuspensionService
{
    Task<WorkflowSuspension> SuspendAsync(SuspendRequest request, CancellationToken cancellationToken = default);

    Task<int> CancelByExecutionAsync(Guid executionLogId, CancellationToken cancellationToken = default);

    Task<WorkflowSuspension?> GetByIdAsync(Guid suspensionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkflowSuspension>> CancelParksOfStateRowAsync(
        Guid workflowId,
        Guid executionStateId,
        bool stateRowWasSuspended,
        ParkedRunJournalEnding journalEnding,
        CancellationToken cancellationToken = default);
}
