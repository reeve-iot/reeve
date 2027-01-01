using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Core.Services;

public sealed class SavedFavourites(IOfflineCacheStore cache, ISessionService session)
{
    public async Task KeepAsync(FavouritesCopy copy)
    {
        ArgumentNullException.ThrowIfNull(copy);

        if (copy.Owner != session.Identity())
        {
            return;
        }

        await cache.SaveFavouritesAsync(copy, CancellationToken.None).ConfigureAwait(false);

        if (copy.Owner != session.Identity())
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
        if (copy is not null && copy.Owner != session.Identity())
        {
            await cache.ClearAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
