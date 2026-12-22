using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositorySynchronizer(
    ReeveDbContext db,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter,
    IRepositorySyncs repositorySyncs)
{
    public async Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a blueprint repository is refused.");

        var result = await repositorySyncs.SyncAsync(
            RepositorySyncKind.Blueprint, repo.Id, userId, RepositorySyncTrigger.Requested, cancellationToken);
        if (result.FailureMessage is { } failure)
            await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.synced", BlueprintAuditEntities.Repository, repo.Id, new { repo.Name, LastSyncStatus = BlueprintSyncStatus.Error, repo.LastCommitSha, LastSyncError = failure }), cancellationToken);
        result.ThrowIfNotSynced(() => new BlueprintRepositoryNotFoundException(repo.Id));
    }
}
