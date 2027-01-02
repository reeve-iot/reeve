using System.Net;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class FavouritesService : IFavouritesService, IFavouritesChangeSignal
{
    private const string ServerTooOldMessage =
        "This Reeve server is too old to change favourites from the app. Update the server.";

    private readonly IReeveApiClient _apiClient;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly IViewModeService? _viewMode;

    public FavouritesService(IReeveApiClient apiClient, IViewModeService? viewMode = null, IDeviceUpdatesClient? updatesClient = null)
    {
        if (updatesClient is not null)
        {
            updatesClient.DataChanged += OnDataChanged;
        }

        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _viewMode = viewMode;
    }

    public event EventHandler? Changed;

    public async Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = await _apiClient.GetMyPreferencesAsync(ct).ConfigureAwait(false);
            _viewMode?.Observe(response.CustomProperties);
            return response.FavoriteDeviceIds.ToList();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default)
        => WriteAsync(
            () => _apiClient.AddFavouriteAsync(deviceId, ct),
            intendedSatisfied: adopted => adopted.Contains(deviceId),
            ct);

    public Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default)
        => WriteAsync(
            () => _apiClient.RemoveFavouriteAsync(deviceId, ct),
            intendedSatisfied: adopted => !adopted.Contains(deviceId),
            ct);

    private async Task<FavouriteWriteResult> WriteAsync(
        Func<Task<UserPreferencesResponse>> write,
        Func<IReadOnlyList<Guid>, bool> intendedSatisfied,
        CancellationToken ct)
    {
        FavouriteWriteResult result;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = await write().ConfigureAwait(false);
            var adopted = response.FavoriteDeviceIds.ToList();
            result = new FavouriteWriteResult(adopted, intendedSatisfied(adopted));
        }
        catch (ApiException exception)
            when (exception.StatusCode is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.MethodNotAllowed)
        {
            throw new ApiException(exception.StatusCode, ServerTooOldMessage);
        }
        finally
        {
            _writeGate.Release();
        }

        RaiseChanged();
        return result;
    }

    private void OnDataChanged(ServerChanges changes)
    {
        if (changes.Has(ChangeKind.Preferences))
        {
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler)handler)(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"FavouritesService: a favourites-change subscriber threw — {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
