using Reeve.Contracts;

namespace Reeve.Application.Widgets;

public interface IWidgetPreviewSessionService
{
    Task<WidgetPreviewSessionDto> CreateAsync(Guid userId, Guid repoId, string widgetId, CancellationToken cancellationToken = default);
    Task<WidgetPreviewSessionDto?> GetAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default);
    Task EndAsync(Guid sessionId, CancellationToken cancellationToken = default);
}
