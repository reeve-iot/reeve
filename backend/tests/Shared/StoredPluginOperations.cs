using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Tests.Shared;

internal sealed class StoredPluginOperations(ReeveDbContext db) : IPluginOperations
{
    private readonly DbContextOptions<ReeveDbContext> options = (DbContextOptions<ReeveDbContext>)db.GetService<IDbContextOptions>();

    public Func<Task>? Opened { get; set; }

    public async Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        if (await own.PluginOperations.AsNoTracking().SingleOrDefaultAsync(
                row => row.PluginTypeId == start.PluginTypeId && row.FinishedUtc == null, cancellationToken) is { } running)
            throw new PluginOperationRunningException(running);

        var operation = new PluginOperation(
            start.Kind, start.PluginTypeId, start.RepositoryId, start.FromVersion, start.ToVersion, start.ActorUserId,
            "replica-1", DateTimeOffset.UtcNow, start.IsSubscriptionAttempt);
        own.PluginOperations.Add(operation);
        await own.SaveChangesAsync(cancellationToken);
        if (Opened is { } opened)
        {
            Opened = null;
            await opened();
        }

        return operation;
    }

    public Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.EnterPool(DateTimeOffset.UtcNow), cancellationToken);

    public async Task RequestAbandonAsync(Guid intentId, CancellationToken cancellationToken)
    {
        var owner = (await OpenAsync(cancellationToken)).SingleOrDefault(row => row.WorkloadUpdateIntentIds.Contains(intentId));
        if (owner is not null)
            await ChangeAsync(owner.Id, operation => operation.RequestAbandon(DateTimeOffset.UtcNow), cancellationToken);
    }

    public async Task<bool> ConcludeAsync(
        PluginOperation judged, PluginOperationOutcome outcome, string? reasonCode, string? reason, CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        var operation = await own.PluginOperations.SingleOrDefaultAsync(
            row => row.Id == judged.Id && row.FinishedUtc == null, cancellationToken) ?? throw new PluginOperationEndedException();
        if (operation.HasMovedSince(judged))
            return false;

        operation.Conclude(outcome, reasonCode, reason, DateTimeOffset.UtcNow);
        await PluginOperationBooking.BookAsync(own, operation, new Reeve.Infrastructure.Authentication.SystemClock(), 3, NullLogger.Instance, cancellationToken);
        await own.SaveChangesAsync(cancellationToken);
        return true;
    }

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Conclude(PluginOperationOutcome.Completed, null, null, DateTimeOffset.UtcNow), cancellationToken);

    public async Task<bool> FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken)
    {
        var failed = false;
        await ChangeAsync(operationId, operation =>
        {
            failed = operation.CommittedUtc is null;
            operation.Conclude(
                failed ? PluginOperationOutcome.Failed : PluginOperationOutcome.Completed, reasonCode, reason, DateTimeOffset.UtcNow);
        }, cancellationToken);
        return failed;
    }

    public async Task<IReadOnlyList<PluginOperation>> OpenAsync(CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        return await own.PluginOperations.AsNoTracking().Where(row => row.FinishedUtc == null).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PluginOperation>> LatestPerTypeAsync(CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        return [.. (await own.PluginOperations.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(row => row.PluginTypeId).Select(ofType => ofType.MaxBy(row => row.StartedUtc)!)];
    }

    private async Task ChangeAsync(Guid operationId, Action<PluginOperation> change, CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        var operation = await own.PluginOperations.SingleOrDefaultAsync(
            row => row.Id == operationId && row.FinishedUtc == null, cancellationToken) ?? throw new PluginOperationEndedException();
        change(operation);
        await own.SaveChangesAsync(cancellationToken);
    }
}
