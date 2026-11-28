using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed class SignInMethodReader(ReeveDbContext dbContext, IOidcSettingsReader oidcSettings) : ISignInMethodReader
{
    public async Task<SignInMethodSnapshot> ReadAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .Include(entity => entity.ExternalIdentityLinks)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken);

        if (user is null)
        {
            return new SignInMethodSnapshot(false, []);
        }

        var settings = await oidcSettings.ReadAsync(cancellationToken);

        var liveProviders = settings.Enabled
            ? settings.Providers.ToDictionary(provider => provider.Issuer, StringComparer.Ordinal)
            : new Dictionary<string, OidcProviderConfig>(StringComparer.Ordinal);

        var usable = user.ExternalIdentityLinks
            .Where(link => liveProviders.ContainsKey(link.Issuer))
            .Select(link => new UsableProviderLink(
                link.Id,
                liveProviders[link.Issuer].Id,
                link.ProviderName ?? liveProviders[link.Issuer].Name,
                link.Issuer,
                link.Subject))
            .ToList();

        return new SignInMethodSnapshot(user.LocalCredential is not null, usable);
    }
}
