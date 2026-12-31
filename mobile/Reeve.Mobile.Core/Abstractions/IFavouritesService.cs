namespace Reeve.Mobile.Core.Abstractions;

public interface IFavouritesService
{
    Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default);

    Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default);

    Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default);
}

public sealed record FavouriteWriteResult(IReadOnlyList<Guid> Favourites, bool AppliedAsRequested);
