using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Tests.Shared;

internal sealed class StoredPluginOperations(ReeveDbContext db) : IPluginOperations
{
    private readonly DbContextOptions<ReeveDbContext> options = (DbContextOptions<ReeveDbContext>)db.GetService<IDbContextOptions>();

    public async Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken)
    {
        await using var own = new ReeveDbContext(options);
        if (await own.PluginOperations.AsNoTracking().SingleOrDefaultAsync(
                row => row.PluginTypeId == start.PluginTypeId && row.FinishedUtc == null, cancellationToken) is { } running)
            throw new PluginOperationRunningException(running);

        var operation = new PluginOperation(
            start.Kind, start.PluginTypeId, start.RepositoryId, start.FromVersion, start.ToVersion, start.ActorUserId,
            "replica-1", DateTimeOffset.UtcNow);
        own.PluginOperations.Add(operation);
        await own.SaveChangesAsync(cancellationToken);
        return operation;
    }

    public Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.EnterPool(DateTimeOffset.UtcNow), cancellationToken);

    public Task AwaitContainersAsync(Guid operationId, Guid? workloadUpdateIntentId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.AwaitContainers(workloadUpdateIntentId, DateTimeOffset.UtcNow), cancellationToken);

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Finish(DateTimeOffset.UtcNow), cancellationToken);

    public Task FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Fail(reasonCode, reason, DateTimeOffset.UtcNow), cancellationToken);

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
