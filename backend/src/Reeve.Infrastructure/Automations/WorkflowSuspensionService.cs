using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

using Reeve.Infrastructure.Workflows;

namespace Reeve.Infrastructure.Automations;

public sealed class WorkflowSuspensionService : IWorkflowSuspensionService
{
    public const int MaxPayloadBytes = 256 * 1024;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DomainMetrics _metrics;

    private readonly ExpressionDependencyWalker _keyWalker = ExpressionDependencyWalker.For(ReeveExpressionNamespaces.All);

    public WorkflowSuspensionService(
        IServiceScopeFactory scopeFactory,
        DomainMetrics metrics)
    {
        _scopeFactory = scopeFactory;
        _metrics = metrics;
    }

    public async Task<WorkflowSuspension> SuspendAsync(SuspendRequest request, CancellationToken cancellationToken = default)
    {
        var payloadByteCount = Encoding.UTF8.GetByteCount(request.StatePayloadJson);
        if (payloadByteCount > MaxPayloadBytes)
            throw new SuspendPayloadTooLargeException(payloadByteCount);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var suspension = new WorkflowSuspension(
            Guid.NewGuid(),
            request.ExecutionLogId,
            request.WorkflowId,
            request.BlockId,
            request.Kind,
            request.ConfigJson,
            request.StatePayloadJson,
            request.SuspendedAtUtc,
            request.TimeoutAtUtc);

        db.WorkflowSuspensions.Add(suspension);
        foreach (var key in WorkflowSuspensionWaker.DependencyKeysOf(
                     request.Kind, request.ConfigJson, _keyWalker, WorkflowGraphHelpers.JsonOptions))
            db.WorkflowSuspensionDependencyKeys.Add(new WorkflowSuspensionDependencyKey(suspension.Id, key));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return suspension;
    }


    public async Task<int> CancelByExecutionAsync(Guid executionLogId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var now = DateTimeOffset.UtcNow;
        var cancelledOutcome = """{"outcome":"cancelled"}""";

        await db.WorkflowSuspensionDependencyKeys
            .Where(key => db.WorkflowSuspensions.Any(row => row.Id == key.SuspensionId
                && row.ExecutionLogId == executionLogId && row.Status == WorkflowSuspensionStatus.Suspended))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        var affected = await db.WorkflowSuspensions
            .Where(row => row.ExecutionLogId == executionLogId && row.Status == WorkflowSuspensionStatus.Suspended)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Status, WorkflowSuspensionStatus.Cancelled)
                .SetProperty(row => row.ResolvedAtUtc, (DateTimeOffset?)now)
                .SetProperty(row => row.OutcomeJson, cancelledOutcome), cancellationToken).ConfigureAwait(false);

        return affected;
    }

    public async Task<IReadOnlyList<WorkflowSuspension>> CancelParksOfStateRowAsync(
        Guid workflowId,
        Guid executionStateId,
        bool stateRowWasSuspended,
        ParkedRunJournalEnding journalEnding,
        CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var now = DateTimeOffset.UtcNow;
        var cancelledOutcome = """{"outcome":"cancelled"}""";

        var candidates = await db.WorkflowSuspensions
            .AsNoTracking()
            .Where(s => s.WorkflowId == workflowId
                        && (s.Status == WorkflowSuspensionStatus.Suspended
                            || (stateRowWasSuspended
                                && (s.Status == WorkflowSuspensionStatus.Resumed
                                    || s.Status == WorkflowSuspensionStatus.TimedOut)
                                && !db.WorkflowSuspensions.Any(newer =>
                                    newer.ExecutionLogId == s.ExecutionLogId
                                    && newer.SuspendedAtUtc > s.SuspendedAtUtc)))
                        && db.WorkflowExecutionLogs.Any(log =>
                            log.Id == s.ExecutionLogId && log.Status == WorkflowExecutionStatus.Running))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var cancelled = new List<WorkflowSuspension>();
        foreach (var row in candidates)
        {
            if (StateRowOf(row.StatePayloadJson) != executionStateId)
                continue;

            await CompleteRunningJournalAsync(db, row, journalEnding, now, cancellationToken).ConfigureAwait(false);

            var affected = await CancelRowAsync(db, row, now, cancelledOutcome, cancellationToken).ConfigureAwait(false);

            if (affected == 0)
                continue;
            cancelled.Add(row);

            await db.WorkflowSuspensionDependencyKeys
                .Where(key => key.SuspensionId == row.Id)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

            if (stateRowWasSuspended && DomainMetrics.SuspensionKindLabel.Of(row.Kind) is { } kindLabel)
                _metrics.RecordSuspensionResolved(kindLabel,
                    DomainMetrics.SuspensionOutcomeLabel.Cancelled, (now - row.SuspendedAtUtc).TotalSeconds);
        }

        return cancelled;
    }


    private static async Task CompleteRunningJournalAsync(
        WorkflowDbContext db,
        WorkflowSuspension row,
        ParkedRunJournalEnding journalEnding,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var journal = await db.WorkflowExecutionLogs
            .FirstOrDefaultAsync(log => log.Id == row.ExecutionLogId, cancellationToken)
            .ConfigureAwait(false);
        if (journal is { Status: WorkflowExecutionStatus.Running })
        {
            journal.Complete(journalEnding.Status, now, journalEnding.Reason);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> CancelRowAsync(
        WorkflowDbContext db,
        WorkflowSuspension row,
        DateTimeOffset now,
        string cancelledOutcome,
        CancellationToken cancellationToken)
    {
        var takenAs = row.Status;
        var affected = 0;
        for (var attempt = 0; attempt < 3 && affected == 0; attempt++)
        {
            if (attempt > 0)
            {
                var current = await db.WorkflowSuspensions.AsNoTracking()
                    .Where(s => s.Id == row.Id).Select(s => (WorkflowSuspensionStatus?)s.Status)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (current is not (WorkflowSuspensionStatus.Suspended or WorkflowSuspensionStatus.Resumed
                    or WorkflowSuspensionStatus.TimedOut))
                    break;
                takenAs = current.Value;
            }

            var expected = takenAs;
            affected = await db.WorkflowSuspensions
                .Where(s => s.Id == row.Id && s.Status == expected)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.Status, WorkflowSuspensionStatus.Cancelled)
                    .SetProperty(s => s.ResolvedAtUtc, (DateTimeOffset?)now)
                    .SetProperty(s => s.OutcomeJson, cancelledOutcome), cancellationToken).ConfigureAwait(false);
        }

        return affected;
    }

    public async Task<WorkflowSuspension?> GetByIdAsync(Guid suspensionId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        return await db.WorkflowSuspensions.AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == suspensionId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static Guid? StateRowOf(string statePayloadJson)
    {
        try
        {
            return System.Text.Json.JsonSerializer
                .Deserialize<WorkflowSuspensionStatePayload>(statePayloadJson, WorkflowGraphHelpers.JsonOptions)
                ?.ExecutionStateId;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

}
