using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintDtos
{
    public static BlueprintRepositoryDto ToDto(BlueprintRepository repo) => new(
        repo.Id,
        repo.Name,
        repo.Url,
        repo.Branch,
        repo.Path,
        repo.RawUrlTemplate,
        repo.LastFetchedUtc,
        repo.LastCommitSha,
        repo.LastSyncStatus.ToString(),
        repo.LastSyncError,
        repo.Enabled,
        repo.TrustLevel.ToString(),
        repo.CreatedByUserId,
        repo.CreatedUtc,
        repo.CredentialId,
        repo.OwnerIndexId);

    public static BlueprintInstallationDto ToDto(BlueprintInstallation installation) => new(
        installation.Id,
        installation.WorkflowId,
        installation.RepositoryId,
        installation.BlueprintId,
        installation.InstalledVersion,
        installation.SourceVersion,
        installation.PinnedToVersion,
        installation.InstalledUtc,
        installation.InstalledByUserId,
        installation.InputBindingsJson,
        installation.Status.ToString());
}
