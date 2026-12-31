using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Blueprints;

public interface IBlueprintRepositoryService
{
    Task<BlueprintRepositoryDto> AddRepositoryAsync(Guid userId, AddBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<BlueprintRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default);
    Task DeleteRepositoryAsync(Guid userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
    Task<BlueprintRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
    Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<BlueprintSummaryDto>> ListBlueprintsAsync(string? tag, Guid? repoId, string? trust, string? search, Guid? currentUserId, CancellationToken cancellationToken = default);
    Task<BlueprintDetailsDto> GetBlueprintDetailsAsync(Guid repoId, string blueprintId, Guid? currentUserId, CancellationToken cancellationToken = default);
    Task<InstallBlueprintResponse> InstallBlueprintAsync(Guid userId, Guid homeId, Guid repoId, string blueprintId, InstallBlueprintWithInputsRequest request, bool approveScripts, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<UpdateAvailableDto>> CheckForUpdatesAsync(Guid userId, CancellationToken cancellationToken = default);
    Task UninstallBlueprintAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default);

    Task<BlueprintInstallationDto> GetInstallationAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<BlueprintInstallationDto>> GetInstallationsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<UpdateBlueprintResult> UpdateInstallationAsync(Guid userId, Guid homeId, Guid installationId, bool approveScripts = false, bool discardDraft = false, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<BindingValidationError>> GetBindingErrorsAsync(Guid userId, Guid homeId, Guid installationId, CancellationToken cancellationToken = default);
    Task<BlueprintInstallationDto> RepairInstallationAsync(Guid userId, Guid homeId, Guid installationId, RepairInstallationRequest request, bool approveScripts = false, bool discardDraft = false, CancellationToken cancellationToken = default);
    Task<BlueprintRollbackResponse> RollbackInstallationAsync(Guid userId, Guid homeId, Guid repoId, string blueprintId, BlueprintRollbackRequest request, bool approveScripts = false, bool discardDraft = false, CancellationToken cancellationToken = default);
    Task ValidateAllInstallationsAsync(Guid userId, Guid homeId, CancellationToken cancellationToken = default);
}
