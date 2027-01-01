using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed class PluginOperations(
    IServiceScopeFactory scopes,
    IBackendReplicas replicas,
    TimeProvider time,
    ISystemClock clock,
    IOptions<PluginsOptions> options,
    ILogger<PluginOperations> logger) : IPluginOperations
{
    private const int KeptPerType = 5;

    public async Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken)
    {
        var operation = new PluginOperation(
            start.Kind, start.PluginTypeId, start.RepositoryId, start.FromVersion, start.ToVersion,
            start.ActorUserId, replicas.Self.ReplicaId, time.GetUtcNow(), start.IsSubscriptionAttempt);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await DeleteOldAsync(db, start.PluginTypeId, cancellationToken).ConfigureAwait(false);
        db.PluginOperations.Add(operation);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new PluginOperationRunningException(await RunningAsync(db, start.PluginTypeId, cancellationToken).ConfigureAwait(false));
        }

        return operation;
    }

    public Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, (operation, now) => operation.EnterPool(now), cancellationToken);

    public async Task RequestAbandonAsync(Guid intentId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var owner = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginOperations
            .AsNoTracking()
            .OwningIntentAsync(intentId, cancellationToken)
            .ConfigureAwait(false);
        if (owner is not null)
        {
            await UnlessEndedAsync(
                owner.Id, (operation, now) => operation.RequestAbandon(now), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> ConcludeAsync(
        PluginOperation judged, PluginOperationOutcome outcome, string? reasonCode, string? reason, CancellationToken cancellationToken)
    {
        var concluded = false;
        await ChangeAsync(
            judged.Id,
            async (db, operation, now) =>
            {
                concluded = !operation.HasMovedSince(judged);
                if (concluded)
                {
                    operation.Conclude(outcome, reasonCode, reason, now);
                    await PluginOperationBooking.BookAsync(
                        db, operation, clock, options.Value.AutoUpdateMaxAttempts, logger, cancellationToken).ConfigureAwait(false);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return concluded;
    }

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        UnlessEndedAsync(
            operationId, (operation, now) => operation.Conclude(PluginOperationOutcome.Completed, null, null, now), cancellationToken);

    public async Task<bool> FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken)
    {
        var failed = false;
        await ChangeAsync(
            operationId,
            (operation, now) =>
            {
                failed = operation.CommittedUtc is null;
                operation.Conclude(
                    failed ? PluginOperationOutcome.Failed : PluginOperationOutcome.Completed, reasonCode, reason, now);
            },
            cancellationToken).ConfigureAwait(false);
        return failed;
    }

    public async Task<IReadOnlyList<PluginOperation>> OpenAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginOperations
            .AsNoTracking()
            .Where(operation => operation.FinishedUtc == null)
            .OrderBy(operation => operation.StartedUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PluginOperation>> LatestPerTypeAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginOperations
            .AsNoTracking()
            .GroupBy(operation => operation.PluginTypeId)
            .Select(ofType => ofType.OrderByDescending(operation => operation.StartedUtc).First())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task UnlessEndedAsync(
        Guid operationId, Action<PluginOperation, DateTimeOffset> change, CancellationToken cancellationToken)
    {
        try
        {
            await ChangeAsync(operationId, change, cancellationToken).ConfigureAwait(false);
        }
        catch (PluginOperationEndedException)
        {
            logger.LogDebug("The operation {OperationId} had ended, so nothing was recorded on it.", operationId);
        }
    }

    private Task ChangeAsync(Guid operationId, Action<PluginOperation, DateTimeOffset> change, CancellationToken cancellationToken) =>
        ChangeAsync(
            operationId,
            (_, operation, now) =>
            {
                change(operation, now);
                return Task.CompletedTask;
            },
            cancellationToken);

    private async Task ChangeAsync(
        Guid operationId, Func<ReeveDbContext, PluginOperation, DateTimeOffset, Task> change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var operation = await db.PluginOperations
            .SingleOrDefaultAsync(row => row.Id == operationId && row.FinishedUtc == null, cancellationToken)
            .ConfigureAwait(false) ?? throw new PluginOperationEndedException();
        await change(db, operation, time.GetUtcNow()).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception) when (exception.Entries.Any(entry => entry.Entity is PluginOperation))
        {
            throw new PluginOperationEndedException(exception);
        }
    }

    private static Task<PluginOperation?> RunningAsync(ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken) =>
        db.PluginOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.PluginTypeId == pluginTypeId && row.FinishedUtc == null, cancellationToken);

    private static Task<int> DeleteOldAsync(ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken) =>
        db.PluginOperations
            .Where(row => db.PluginOperations
                .Where(finished => finished.PluginTypeId == pluginTypeId && finished.FinishedUtc != null)
                .OrderByDescending(finished => finished.StartedUtc)
                .Skip(KeptPerType)
                .Select(finished => finished.Id)
                .Contains(row.Id))
            .ExecuteDeleteAsync(cancellationToken);
}
