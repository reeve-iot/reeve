using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositorySynchronizer(
    ReeveDbContext db,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter,
    IClusterMutexProvider syncLocks,
    IServiceScopeFactory scopeFactory)
{
    public static string SyncLockKey(Guid repositoryId) => $"blueprint-repository-sync:{repositoryId:N}";

    public async Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a blueprint repository is refused.");

        try
        {
            await SyncRepositoryStagedAsync(repo.Id, fetchWhenRevisionUnknown: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not BlueprintRepositorySyncInProgressException and not BlueprintRepositoryNotFoundException)
        {
            if (!await RecordSyncFailureAsync(repo.Id, ex, cancellationToken))
                throw new BlueprintRepositoryNotFoundException(repo.Id);
            await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.synced", BlueprintRepositoryAdministration.RepositoryAuditEntity, repo.Id, new { repo.Name, LastSyncStatus = BlueprintSyncStatus.Error, repo.LastCommitSha, LastSyncError = ex.Message }), cancellationToken);
            throw;
        }
    }

    public async Task SyncRepositoryStagedAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        await using var syncLock = await syncLocks.TryAcquireAsync(SyncLockKey(repositoryId), cancellationToken)
            ?? throw new BlueprintRepositorySyncInProgressException(repositoryId);
        using var heldLock = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, syncLock.Lost);
        await using var unitOfWork = scopeFactory.CreateAsyncScope();
        var unit = unitOfWork.ServiceProvider.GetRequiredService<BlueprintRepositoryService>();
        try
        {
            await unit.SyncRepositoryUnderLockAsync(repositoryId, fetchWhenRevisionUnknown, heldLock.Token);
        }
        catch (OperationCanceledException) when (syncLock.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BlueprintRepositorySyncInProgressException(repositoryId);
        }
    }

    public async Task<bool> RecordSyncFailureAsync(Guid repositoryId, Exception failure, CancellationToken cancellationToken)
    {
        await using var unitOfWork = scopeFactory.CreateAsyncScope();
        var unit = unitOfWork.ServiceProvider.GetRequiredService<BlueprintRepositoryService>();
        return await unit.RecordSyncFailureInUnitAsync(repositoryId, failure.Message, cancellationToken);
    }
}
