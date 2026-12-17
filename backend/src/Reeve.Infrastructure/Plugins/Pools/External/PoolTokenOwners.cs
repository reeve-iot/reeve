using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public sealed record PoolOwner(string PoolId, string TokenHash);

public static class PoolTokenOwners
{
    public static async Task<PoolOwner?> FindAsync(ReeveDbContext database, string? rawToken, CancellationToken cancellationToken)
    {
        if (!PoolTokens.TryParse(rawToken))
        {
            return null;
        }

        var hash = PoolTokens.Hash(rawToken!);
        var owner = await database.PluginPools
            .AsNoTracking()
            .Where(pool => pool.TokenHash == hash && pool.ApplicationId != null)
            .Select(pool => pool.Id)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return owner is null ? null : new PoolOwner(owner, hash);
    }
}
