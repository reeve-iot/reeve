using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Widgets;

public interface IWidgetRepositoryService
{
    Task<WidgetRepositoryDto> AddRepositoryAsync(Guid userId, AddWidgetRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<IReadOnlyCollection<WidgetRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default);
    Task DeleteRepositoryAsync(Guid userId, Guid repoId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<WidgetRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateWidgetRepositoryRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task SyncRepositoryAsync(Guid? userId, Guid repoId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
    Task<IReadOnlyCollection<WidgetSummaryDto>> ListWidgetsAsync(string? tag, Guid? repoId, string? trust, string? search, CancellationToken cancellationToken = default);
    Task<WidgetDetailsDto> GetWidgetDetailsAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default);
    Task<WidgetInstallationDto> InstallWidgetAsync(Guid userId, Guid repoId, string widgetId, CancellationToken cancellationToken = default);
    Task<WidgetInstallationDto> UpdateWidgetAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default);
    Task UninstallWidgetAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default);
    Task<string> GetInstalledManifestJsonAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<InstalledWidgetRuntimeContent> GetInstalledRuntimeAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<InstalledWidgetFileContent> GetInstalledFileAsync(Guid installationId, string fileName, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<WidgetUpdateAvailableDto>> CheckForUpdatesAsync(CancellationToken cancellationToken = default);

    Task<InstalledWidgetRuntimeContent?> GetInstalledRuntimeFromCacheAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default);

    Task<InstalledWidgetFileContent?> GetCacheFileAsync(Guid repoId, string widgetId, string fileName, CancellationToken cancellationToken = default);
}

public sealed record InstalledWidgetRuntimeContent(IReadOnlyCollection<string> BundleFiles);

public sealed record InstalledWidgetFileContent(string FileName, byte[] Content, string ContentType);
