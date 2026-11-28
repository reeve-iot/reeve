using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Services;

public sealed class ViewModeService : IViewModeService
{
    private readonly IReeveApiClient apiClient;
    private readonly TimeProvider time;
    private volatile ViewMode current = ViewMode.Basic;
    private long observedAtTimestamp;

    public ViewModeService(IReeveApiClient apiClient, TimeProvider? time = null)
    {
        this.apiClient = apiClient;
        this.time = time ?? TimeProvider.System;
    }

    public ViewMode Current => current;

    public async Task<ViewMode> RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var preferences = await apiClient.GetMyPreferencesAsync(cancellationToken).ConfigureAwait(false);
            Observe(preferences.CustomProperties);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return current;
    }

    public Task<ViewMode> RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        var observedAt = Interlocked.Read(ref observedAtTimestamp);
        return observedAt != 0 && time.GetElapsedTime(observedAt) < maxAge
            ? Task.FromResult(current)
            : RefreshAsync(cancellationToken);
    }

    public void Observe(IReadOnlyDictionary<string, object?>? customProperties)
    {
        current = DeviceVisibility.ResolveViewMode(customProperties);
        Interlocked.Exchange(ref observedAtTimestamp, time.GetTimestamp());
    }

    public void Reset()
    {
        current = ViewMode.Basic;
        Interlocked.Exchange(ref observedAtTimestamp, 0);
    }
}
