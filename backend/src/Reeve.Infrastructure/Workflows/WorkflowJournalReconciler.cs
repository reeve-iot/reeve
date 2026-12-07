using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows;

public sealed partial class WorkflowJournalReconciler(
    IStrandedJournalEntryStore store,
    ReeveWorkflow.Core.Execution.WorkflowRunResumer runResumer,
    ReeveWorkflow.Core.Hosting.IWorkflowRunScopeFactory scopes,
    IOptions<WorkflowOptions> options,
    ILogger<WorkflowJournalReconciler> logger)
{
    private readonly WorkflowOptions _opts = options.Value;

    internal static (WorkflowExecutionStatus Status, string? Reason) EndingFor(StrandedJournalEntry stranded)
    {
        if (stranded is { StateStatus: WorkflowExecutionStateStatus.Completed, FailureReason: null })
            return (WorkflowExecutionStatus.Succeeded, null);

        var status = stranded switch
        {
            { FailureReason: ReeveWorkflow.Core.Execution.WorkflowRunRecoverySweep.DispatchedByAnotherRunReason }
                => WorkflowExecutionStatus.Cancelled,

            { StateStatus: WorkflowExecutionStateStatus.Failed } => WorkflowExecutionStatus.Failed,
            _ => WorkflowExecutionStatus.Cancelled,
        };

        return (status,
            $"{StrandedReason}: the run's state row ended {stranded.StateStatus} "
            + $"({stranded.FailureReason ?? "no reason"}) while this entry was still running; "
            + "the run was replayed under another entry or ended by a recovery.");
    }

    internal const string StrandedReason = ReeveWorkflow.Core.Execution.WorkflowRunResumer.RunStateEndedReason;

    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<StrandedJournalEntry> stranded;
        try
        {
            stranded = await store.FindStrandedAsync(
                DateTimeOffset.UtcNow - TimeSpan.FromMinutes(_opts.JournalReconcileGraceMinutes),
                _opts.JournalReconcileMaxBatch,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Journal reconcile: could not read the entries left open over an ended run.");
            return;
        }

        if (stranded.Count == 0) return;

        LogOpenEntriesClosing(logger, stranded.Count);

        var refused = 0;
        foreach (var entry in stranded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (status, reason) = EndingFor(entry);

            if (!await CloseAsync(entry.EntryId, status, reason, cancellationToken))
            {
                refused++;
                continue;
            }

            LogEntryNoLongerOpen(logger, entry.EntryId, status, entry.ExecutionId, entry.StateStatus, entry.OpenedAtUtc);
        }

        if (refused > 0)
            logger.LogWarning(
                "Journal reconcile: {Refused} of {Count} entries could not be closed and stay open for now.",
                refused, stranded.Count);
    }

    private async Task<bool> CloseAsync(
        Guid entryId, WorkflowExecutionStatus status, string? reason, CancellationToken cancellationToken)
    {
        if (reason is not null)
            return await runResumer.CloseEntryAsync(entryId, status, reason, cancellationToken);

        try
        {
            using var scope = scopes.CreateScope();
            var entry = await scope.Journal.LoadRunAsync(entryId, cancellationToken);

            if (entry is null || entry.Status != WorkflowExecutionStatus.Running) return true;

            entry.Complete(status, DateTimeOffset.UtcNow);
            await scope.Journal.SaveRunAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Journal reconcile: could not close entry {EntryId} as {Status}.", entryId, status);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Journal reconcile: {Count} journal entr(ies) are open over a run that has ended; closing them.")]
    private static partial void LogOpenEntriesClosing(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Journal reconcile: entry {EntryId} is no longer open — this pass wrote {Status} unless something had ended it first. Its run {ExecutionId} ended as {StateStatus} at the latest, and the entry had been open since {OpenedAt}.")]
    private static partial void LogEntryNoLongerOpen(ILogger logger, Guid entryId, WorkflowExecutionStatus status, Guid executionId, WorkflowExecutionStateStatus? stateStatus, DateTimeOffset openedAt);
}
