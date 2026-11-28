using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Abstractions;

public interface IViewModeService
{
    ViewMode Current { get; }

    Task<ViewMode> RefreshAsync(CancellationToken cancellationToken = default);

    Task<ViewMode> RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken = default);

    void Observe(IReadOnlyDictionary<string, object?>? customProperties);

    void Reset();
}
