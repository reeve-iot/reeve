#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows;

public enum WorkflowRunCancelOutcome
{
    Cancelled,
    NotFound,
    AlreadyEnded,
    ChangedConcurrently,
}

public sealed record WorkflowRunCancelResult(WorkflowRunCancelOutcome Outcome, WorkflowExecutionStateStatus? EndedStatus = null);

public sealed partial class WorkflowRunCanceller(
    IWorkflowExecutionStateStore stateStore,
    IWorkflowSuspensionService suspensions,
    WorkflowRunResumer runResumer,
    IWorkflowExecutionNotifier notifier,
    IMachineRunStore machineRuns,
    IBackendCluster cluster,
    ILogger<WorkflowRunCanceller> logger)
{
    public static IReadOnlyList<WorkflowExecutionStateStatus> LiveStatuses { get; } =
    [
        WorkflowExecutionStateStatus.Pending,
        WorkflowExecutionStateStatus.Running,
        WorkflowExecutionStateStatus.Sleeping,
        WorkflowExecutionStateStatus.Waiting,
        WorkflowExecutionStateStatus.Suspended,
    ];

    public async Task<WorkflowRunCancelResult> CancelAsync(Guid executionId, Guid? ofWorkflowId, CancellationToken cancellationToken) =>
        await machineRuns.FindAsync(executionId, cancellationToken).ConfigureAwait(false) is { Row: var machine }
            ? await CancelMachineRunAsync(machine, ofWorkflowId).ConfigureAwait(false)
            : await CancelRunAsync(executionId, ofWorkflowId, [executionId], cancellationToken).ConfigureAwait(false);

    private async Task<WorkflowRunCancelResult> CancelMachineRunAsync(MachineRunRow row, Guid? ofWorkflowId)
    {
        if (ofWorkflowId is { } workflowId && row.WorkflowId != workflowId)
            return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.NotFound);

        var answer = await cluster.Grains.GetGrain<IWorkflowGrain>(row.WorkflowId).Cancel(row.ExecutionId).ConfigureAwait(false);
        return answer switch
        {
            WorkflowCancelAnswer.Cancelled or WorkflowCancelAnswer.ForwardedToRun =>
                new WorkflowRunCancelResult(WorkflowRunCancelOutcome.Cancelled),
            WorkflowCancelAnswer.AlreadyFinished when row.State == MachineRunState.Finished =>
                new WorkflowRunCancelResult(WorkflowRunCancelOutcome.AlreadyEnded, MachineRunViews.StatusOf(row)),
            WorkflowCancelAnswer.AlreadyFinished => new WorkflowRunCancelResult(WorkflowRunCancelOutcome.ChangedConcurrently),
            WorkflowCancelAnswer.Missing => new WorkflowRunCancelResult(WorkflowRunCancelOutcome.NotFound),
            _ => throw new InvalidOperationException($"Unknown workflow cancel answer {answer}."),
        };
    }

    private async Task<WorkflowRunCancelResult> CancelRunAsync(
        Guid executionId, Guid? ofWorkflowId, HashSet<Guid> visited, CancellationToken cancellationToken)
    {
        var row = await stateStore.GetByIdAsync(executionId, cancellationToken).ConfigureAwait(false);
        if (row is null || (ofWorkflowId is { } workflowId && row.WorkflowId != workflowId))
            return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.NotFound);

        if (!LiveStatuses.Contains(row.Status))
            return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.AlreadyEnded, row.Status);

        try
        {
            await stateStore.TransitionAsync(new TransitionRequest
            {
                ExecutionId = executionId,
                FromStatus = row.Status,
                ToStatus = WorkflowExecutionStateStatus.Cancelled,
                CurrentBlockPath = row.CurrentBlockPath,
                VariablesJson = row.VariablesJson,
                OwnedByReplicaId = null
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (StateMismatchException)
        {
            return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.ChangedConcurrently);
        }

        var parks = await EndParksAsync(row, cancellationToken).ConfigureAwait(false);
        var namedEntry = await CloseNamedEntryAsync(row, cancellationToken).ConfigureAwait(false);
        LogRunCancelled(logger, row.WorkflowId, executionId, row.Status);

        IReadOnlyCollection<Guid> parentIds =
        [
            row.ExecutionId,
            .. parks.Select(park => park.ExecutionLogId),
            .. namedEntry is { } entry ? [entry] : Array.Empty<Guid>(),
        ];
        await CancelChildrenAsync(parentIds, visited, cancellationToken).ConfigureAwait(false);
        return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.Cancelled);
    }

    private async Task CancelChildrenAsync(IReadOnlyCollection<Guid> parentIds, HashSet<Guid> visited, CancellationToken cancellationToken)
    {
        var children = await stateStore.ListChildrenAsync(parentIds, LiveStatuses, cancellationToken).ConfigureAwait(false);
        foreach (var child in children)
        {
            if (visited.Add(child))
                await CancelRunAsync(child, ofWorkflowId: null, visited, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Guid?> CloseNamedEntryAsync(WorkflowExecutionStateRow row, CancellationToken cancellationToken)
    {
        if (WorkflowRunCheckpoint.Read(row.VariablesJson) is not { JournalExecutionId: { } entry } checkpoint
            || checkpoint.ExecutionStateId != row.ExecutionId)
            return null;

        await runResumer.CloseEntryAsync(
            entry, ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Cancelled, "cancelled_by_user", cancellationToken).ConfigureAwait(false);
        return entry;
    }

    private async Task<IReadOnlyList<ReeveWorkflow.Core.Model.WorkflowSuspension>> EndParksAsync(
        WorkflowExecutionStateRow row, CancellationToken cancellationToken)
    {
        var ended = await suspensions.CancelParksOfStateRowAsync(
            row.WorkflowId, row.ExecutionId, row.Status == WorkflowExecutionStateStatus.Suspended,
            ParkedRunJournalEnding.CancelledByUser, cancellationToken).ConfigureAwait(false);

        foreach (var park in ended)
        {
            await notifier.NotifyNodeFailedAsync(
                park.WorkflowId, park.ExecutionLogId, park.BlockId,
                new Dictionary<string, object?>(), "Cancelled: the execution was cancelled", 0, cancellationToken).ConfigureAwait(false);
        }

        return ended;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} run {ExecutionId} cancelled from {Status}.")]
    private static partial void LogRunCancelled(ILogger logger, Guid workflowId, Guid executionId, WorkflowExecutionStateStatus status);
}
