using Reeve.Contracts;

namespace Reeve.Application.Blueprints;

public interface IBlueprintMarketplaceService
{
    Task<BlueprintMarketplaceListDto> ListAsync(
        BlueprintMarketplaceListRequest request,
        CancellationToken cancellationToken = default);

    Task<BlueprintMarketplaceDetailDto> GetDetailAsync(
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default);

    Task<int> GetInstallCountAsync(
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<BlueprintVersionDto>> GetInstalledVersionsAsync(
        Guid userId,
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<InstalledBlueprintDto>> GetInstalledBlueprintsAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    Task RecordInstallAsync(
        Guid repositoryId,
        string blueprintSlug,
        string version,
        string contentSnapshotJson,
        string inputBindingsJson,
        Guid installedByUserId,
        CancellationToken cancellationToken = default);

    Task<BlueprintUninstallResponse> UninstallAsync(
        Guid userId, Guid repoId, string blueprintSlug, bool deleteWorkflow,
        CancellationToken cancellationToken = default);

    Task<BlueprintRollbackResponse> RollbackAsync(
        Guid userId,
        Guid homeId,
        Guid repoId,
        string blueprintSlug,
        string targetVersion,
        bool approveScripts = false,
        CancellationToken cancellationToken = default);
}
