using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositoryAdministration(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IDeploymentCapabilities capabilities,
    IFeatureConfig<IndexesConfig> indexesConfig,
    IRepositorySyncs repositorySyncs,
    BlueprintRepositoryUrlAdmission urlAdmission)
{
    public async Task<BlueprintRepositoryDto> AddAsync(Guid userId, AddBlueprintRepositoryRequest request, CapabilityCaller caller, CancellationToken cancellationToken)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Adding a blueprint repository is refused.");
        urlAdmission.EnsureAdmissible(request, userId);

        if (!Enum.TryParse<BlueprintTrustLevel>(request.TrustLevel, ignoreCase: true, out var trustLevel))
            trustLevel = BlueprintTrustLevel.Community;

        if (request.CredentialId is Guid credentialId
            && !await RepositoryAuthorization.CredentialIsAssignableAsync(db, credentialId, cancellationToken))
            throw new InvalidBlueprintRepositoryUrlException(
                request.Url,
                RepositoryAuthorization.UnassignableCredentialReason,
                RepositoryAuthorization.UnassignableCredentialDetail);
        await RepositoryAuthorization.EnsureCredentialHostCoversAsync(db, request.CredentialId, request.Url, cancellationToken);

        var repo = new BlueprintRepository(
            Guid.NewGuid(), request.Name, request.Url,
            string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch,
            "/", request.RawUrlTemplate,
            true, trustLevel, userId, clock.UtcNow,
            credentialId: request.CredentialId);

        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync(cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.created", BlueprintAuditEntities.Repository, repo.Id, new { repo.Name }), cancellationToken);

        return BlueprintDtos.ToDto(repo);
    }

    public async Task<IReadOnlyCollection<BlueprintRepositoryDto>> GetAllAsync(CancellationToken cancellationToken)
    {
        var repos = await db.BlueprintRepositories
            .AsNoTracking()
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        return repos.Select(BlueprintDtos.ToDto).ToArray();
    }

    public async Task<IReadOnlyList<string>> DeleteAsync(Guid userId, Guid repoId, CapabilityCaller caller, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Removing a blueprint repository is refused.");
        indexesConfig.EnsureNotOwnedByDeclared(repo.OwnerIndexId);

        var metadata = new { repo.Id, repo.Name, repo.Url, repo.Branch };
        var snapshotKeys = await BlueprintRepositoryRemoval.StageAsync(db, repo, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.deleted", BlueprintAuditEntities.Repository, repo.Id, metadata), cancellationToken);
        return snapshotKeys;
    }

    public async Task<BlueprintRepositoryDto> UpdateAsync(Guid userId, Guid repoId, UpdateBlueprintRepositoryRequest request, CapabilityCaller caller, CancellationToken cancellationToken)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Editing a blueprint repository is refused.");
        var repo = await db.BlueprintRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        indexesConfig.EnsureNotOwnedByAnyIndex(repo.OwnerIndexId);

        BlueprintRepositoryUrlAdmission.ValidateTemplate(repo.Url, request.RawUrlTemplate ?? repo.RawUrlTemplate);

        repo.UpdateSettings(request.Name, request.Branch, request.Path, request.RawUrlTemplate, request.Enabled);
        await db.SaveChangesAsync(cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.updated", BlueprintAuditEntities.Repository, repo.Id, new { repo.Name, repo.Url, repo.Branch, repo.Enabled }), cancellationToken);

        return BlueprintDtos.ToDto(repo);
    }
}
