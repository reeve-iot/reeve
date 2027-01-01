using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Core.Services;

public sealed class SavedFavourites(IOfflineCacheStore cache, ISessionService session)
{
    public SessionIdentity? CurrentOwner => session.Identity();

    public async Task KeepAsync(SessionIdentity? owner, IReadOnlyList<Guid> deviceIds)
    {
        if (owner is null || owner != CurrentOwner)
        {
            return;
        }

        await cache.SaveFavouritesAsync(new FavouritesCopy(owner, deviceIds), CancellationToken.None).ConfigureAwait(false);

        if (owner != CurrentOwner)
        {
            await cache.ClearAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<FavouritesCopy?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var copy = await cache.LoadFavouritesAsync(cancellationToken).ConfigureAwait(false);
        return copy is not null && session.MayShowCopyOf(copy.Owner) ? copy : null;
    }

    public async Task DropAnotherUsersCopyAsync()
    {
        var copy = await cache.LoadFavouritesAsync(CancellationToken.None).ConfigureAwait(false);
        if (copy is not null && copy.Owner != CurrentOwner)
        {
            await cache.ClearAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
