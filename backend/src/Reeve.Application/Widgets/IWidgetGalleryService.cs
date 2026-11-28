using Reeve.Contracts;

namespace Reeve.Application.Widgets;

public interface IWidgetGalleryService
{
    Task<WidgetGalleryPageDto> ListAsync(WidgetGalleryFilterDto filter, CancellationToken cancellationToken = default);
    Task<WidgetGalleryDetailDto> GetDetailAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<WidgetGalleryInstalledDto>> GetInstalledAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<InstalledWidgetChoiceDto>> GetInstalledChoicesAsync(CancellationToken cancellationToken = default);
    Task<WidgetGalleryUpdateCheckDto> CheckForUpdatesAsync(Guid installationId, CancellationToken cancellationToken = default);
}
