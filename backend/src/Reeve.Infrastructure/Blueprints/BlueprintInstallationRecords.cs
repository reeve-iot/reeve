using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using ReeveWorkflow.EntityFrameworkCore;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintInstallationRecords(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IAuditWriter auditWriter)
{
    public async Task<BlueprintInstallationDto> GetAsync(Guid userId, Guid installationId, CancellationToken cancellationToken)
    {
        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        return BlueprintDtos.ToDto(installation);
    }

    public async Task<IReadOnlyCollection<BlueprintInstallationDto>> GetAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        var installations = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        return installations.Select(BlueprintDtos.ToDto).ToArray();
    }

    public async Task<IReadOnlyCollection<UpdateAvailableDto>> CheckForUpdatesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var installations = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        var result = new List<UpdateAvailableDto>();

        var workflowNames = await WorkflowNamesAsync(
            installations.Select(i => i.WorkflowId), cancellationToken).ConfigureAwait(false);

        var repositoryIds = installations.Select(i => i.RepositoryId).Distinct().ToList();
        var ownerIndexIds = await db.BlueprintRepositories.AsNoTracking()
            .Where(r => repositoryIds.Contains(r.Id))
            .Select(r => r.OwnerIndexId)
            .ToListAsync(cancellationToken);
        var withdrawals = await IndexWithdrawals.LoadAsync(db, ownerIndexIds, cancellationToken);

        var blueprintIds = installations.Select(i => i.BlueprintId).Distinct().ToList();
        var listed = (await db.BlueprintCacheEntries
                .AsNoTracking()
                .Include(e => e.Repository)
                .Where(e => repositoryIds.Contains(e.RepositoryId) && blueprintIds.Contains(e.BlueprintId))
                .ToListAsync(cancellationToken))
            .ToDictionary(e => (e.RepositoryId, e.BlueprintId));

        foreach (var installation in installations)
        {
            var latestEntry = listed.GetValueOrDefault((installation.RepositoryId, installation.BlueprintId));

            if (latestEntry == null)
                continue;

            if (withdrawals.Of(latestEntry.Repository, installation.BlueprintId)
                .OffersUpdate(installation.InstalledVersion, latestEntry.Version))
            {
                result.Add(new UpdateAvailableDto(
                    installation.BlueprintId,
                    installation.RepositoryId,
                    latestEntry.Repository.Name,
                    installation.InstalledVersion,
                    latestEntry.Version,
                    installation.WorkflowId,
                    workflowNames.TryGetValue(installation.WorkflowId, out var name) ? name : string.Empty));
            }
        }

        return result;
    }

    public async Task UninstallAsync(Guid userId, Guid installationId, CancellationToken cancellationToken)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var metadata = new { installation.BlueprintId, installation.RepositoryId, installation.InstalledVersion, installation.WorkflowId };
        db.BlueprintInstallations.Remove(installation);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint.uninstalled", "Blueprint", installationId, metadata), cancellationToken);
    }

    private async Task<Dictionary<Guid, string>> WorkflowNamesAsync(
        IEnumerable<Guid> workflowIds, CancellationToken cancellationToken)
    {
        var ids = workflowIds.Distinct().ToArray();
        return await workflowDb.Workflows.AsNoTracking()
            .Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, cancellationToken)
            .ConfigureAwait(false);
    }
}
