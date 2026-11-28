using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class FavouritesService : IFavouritesService, IFavouritesChangeSignal
{
    private readonly IReeveApiClient _apiClient;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly IViewModeService? _viewMode;

    private IReadOnlyList<Guid>? _lastAdopted;

    public FavouritesService(IReeveApiClient apiClient, IViewModeService? viewMode = null)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _viewMode = viewMode;
    }

    public event EventHandler? Changed;

    public async Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadBaseAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void ClearCache()
    {
        if (_writeGate.Wait(0))
        {
            try
            {
                _lastAdopted = null;
            }
            finally
            {
                _writeGate.Release();
            }
        }
        else
        {
            _lastAdopted = null;
        }
    }

    public Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default)
        => MutateAsync(
            current =>
            {
                var next = current.ToList();
                if (!next.Contains(deviceId))
                {
                    next.Add(deviceId);
                }

                return next;
            },
            intendedSatisfied: adopted => adopted.Contains(deviceId),
            ct);

    public Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default)
        => MutateAsync(
            current => current.Where(id => id != deviceId).ToList(),
            intendedSatisfied: adopted => !adopted.Contains(deviceId),
            ct);

    public Task<FavouriteWriteResult> SetAsync(IReadOnlyList<Guid> deviceIds, CancellationToken ct = default)
    {
        var requested = deviceIds.ToList();
        return MutateAsync(
            _ => requested.ToList(),
            intendedSatisfied: adopted => requested.All(adopted.Contains),
            ct);
    }

    private async Task<FavouriteWriteResult> MutateAsync(
        Func<IReadOnlyList<Guid>, List<Guid>> mutate,
        Func<IReadOnlyList<Guid>, bool> intendedSatisfied,
        CancellationToken ct)
    {
        FavouriteWriteResult result;
        var invalidated = false;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var baseList = _lastAdopted ?? await LoadBaseAsync(ct).ConfigureAwait(false);

            var next = mutate(baseList);
            var request = new UpdateUserPreferencesRequest(next);
            var response = await _apiClient.UpdateMyPreferencesAsync(request, ct).ConfigureAwait(false);

            var adopted = response.FavoriteDeviceIds.ToList();
            _lastAdopted = adopted;
            result = new FavouriteWriteResult(adopted, intendedSatisfied(adopted));
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            _lastAdopted = null;
            invalidated = true;
            throw;
        }
        finally
        {
            _writeGate.Release();
            if (invalidated) RaiseChanged();
        }

        RaiseChanged();
        return result;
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

    private async Task<IReadOnlyList<Guid>> LoadBaseAsync(CancellationToken ct)
    {
        var response = await _apiClient.GetMyPreferencesAsync(ct).ConfigureAwait(false);
        _viewMode?.Observe(response.CustomProperties);
        var list = response.FavoriteDeviceIds.ToList();
        _lastAdopted = list;
        return list;
    }
}
