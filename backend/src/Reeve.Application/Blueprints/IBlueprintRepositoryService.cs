using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Blueprints;

public interface IBlueprintRepositoryService
{
    Task<BlueprintRepositoryDto> AddRepositoryAsync(Guid userId, AddBlueprintRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<IReadOnlyCollection<BlueprintRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default);
    Task DeleteRepositoryAsync(Guid userId, Guid repoId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<BlueprintRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateBlueprintRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task SyncRepositoryAsync(Guid? userId, Guid repoId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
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
    Task ValidateAllInstallationsAsync(Guid userId, Guid homeId, CancellationToken cancellationToken = default);
}
