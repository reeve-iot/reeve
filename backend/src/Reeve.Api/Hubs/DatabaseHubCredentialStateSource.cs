using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.Hubs;

public interface IHubCredentialStateSource
{
    Task<IReadOnlySet<HubCredential>> ReadLiveAsync(IReadOnlyCollection<HubCredential> credentials, CancellationToken cancellationToken);
}

public sealed class DatabaseHubCredentialStateSource(ReeveDbContext db, TimeProvider timeProvider) : IHubCredentialStateSource
{
    public async Task<IReadOnlySet<HubCredential>> ReadLiveAsync(
        IReadOnlyCollection<HubCredential> credentials, CancellationToken cancellationToken)
    {
        var sessionKeys = credentials.Where(credential => credential.Kind == HubCredentialKind.Session)
            .Select(credential => credential.Id).ToArray();
        var tokenIds = credentials.Where(credential => credential.Kind == HubCredentialKind.PersonalAccessToken)
            .Select(credential => Guid.Parse(credential.Id)).ToArray();
        var now = timeProvider.GetUtcNow();
        var activeUsers = db.Users.Where(user => user.Status == UserStatus.Active);

        var sessions = db.UserSessions
            .Where(session => sessionKeys.Contains(session.Key) && session.ExpiresAt > now)
            .Join(activeUsers, session => session.UserId, user => user.Id,
                (session, user) => new { UserId = user.Id, SessionKey = (string?)session.Key, TokenId = (Guid?)null });
        var tokens = db.PersonalAccessTokens
            .Where(token => tokenIds.Contains(token.Id) && token.RevokedAtUtc == null && (token.ExpiresAtUtc == null || token.ExpiresAtUtc > now))
            .Join(activeUsers, token => token.UserId, user => user.Id,
                (token, user) => new { UserId = user.Id, SessionKey = (string?)null, TokenId = (Guid?)token.Id });

        var live = await sessions.Concat(tokens).ToListAsync(cancellationToken);
        return live.Select(row => row.TokenId is { } tokenId
            ? new HubCredential(row.UserId, HubCredentialKind.PersonalAccessToken, tokenId.ToString())
            : new HubCredential(row.UserId, HubCredentialKind.Session, row.SessionKey!)).ToHashSet();
    }
}
