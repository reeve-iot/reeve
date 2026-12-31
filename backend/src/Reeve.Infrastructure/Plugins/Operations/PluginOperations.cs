using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed class PluginOperations(IServiceScopeFactory scopes, IBackendReplicas replicas, TimeProvider time) : IPluginOperations
{
    private const int KeptPerType = 5;

    public async Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken)
    {
        var operation = new PluginOperation(
            start.Kind, start.PluginTypeId, start.RepositoryId, start.FromVersion, start.ToVersion,
            start.ActorUserId, replicas.Self.ReplicaId, time.GetUtcNow());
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

    public Task AwaitContainersAsync(Guid operationId, Guid? workloadUpdateIntentId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, (operation, now) => operation.AwaitContainers(workloadUpdateIntentId, now), cancellationToken);

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, (operation, now) => operation.Finish(now), cancellationToken);

    public Task FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, (operation, now) => operation.Fail(reasonCode, reason, now), cancellationToken);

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

    private async Task ChangeAsync(Guid operationId, Action<PluginOperation, DateTimeOffset> change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var operation = await db.PluginOperations
            .SingleOrDefaultAsync(row => row.Id == operationId && row.FinishedUtc == null, cancellationToken)
            .ConfigureAwait(false) ?? throw new PluginOperationEndedException();
        change(operation, time.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception)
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
