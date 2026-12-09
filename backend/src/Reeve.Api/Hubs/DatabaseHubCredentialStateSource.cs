using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.Hubs;

public sealed class DatabaseHubCredentialStateSource(ReeveDbContext db, ISessionStore sessions, ISystemClock clock) : IHubCredentialStateSource
{
    public Task<SessionReadResult> ReadSessionsAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken) =>
        sessions.GetSessionReadResultAsync(sessionIds, cancellationToken);

    public async Task<IReadOnlyDictionary<string, CredentialAuthorityVerdict>> ReadDatabaseAsync(
        IReadOnlyList<(string ConnectionId, HubCredential Credential)> connections,
        CancellationToken cancellationToken)
    {
        if (connections.Count == 0) return new Dictionary<string, CredentialAuthorityVerdict>();
        var userIds = connections.Select(x => x.Credential.UserId).Distinct().ToArray();
        var patIds = connections.Where(x => x.Credential.Kind == HubCredentialKind.PersonalAccessToken)
            .Select(x => Guid.TryParse(x.Credential.Id, out var id) ? (Guid?)id : null).Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var patIdSet = patIds.ToHashSet();
        var now = clock.UtcNow;
        var rows = await db.Users.AsNoTracking().Where(user => userIds.Contains(user.Id))
            .SelectMany(user => db.PersonalAccessTokens.Where(token => token.UserId == user.Id && patIdSet.Contains(token.Id)).DefaultIfEmpty(),
                (user, token) => new { user.Id, user.Status, PatId = (Guid?)token!.Id, token!.RevokedAtUtc, token.ExpiresAtUtc })
            .ToListAsync(cancellationToken);
        var activeUsers = rows.Where(row => row.Status == UserStatus.Active).Select(row => row.Id).ToHashSet();
        var activePats = rows.Where(row => row.PatId != null && row.RevokedAtUtc == null && (row.ExpiresAtUtc == null || row.ExpiresAtUtc > now))
            .Select(row => row.PatId!.Value).ToHashSet();
        return connections.ToDictionary(x => x.ConnectionId, x =>
        {
            if (!activeUsers.Contains(x.Credential.UserId)) return CredentialAuthorityVerdict.Revoked;
            return x.Credential.Kind == HubCredentialKind.Session
                ? CredentialAuthorityVerdict.Valid
                : Guid.TryParse(x.Credential.Id, out var patId) && activePats.Contains(patId)
                    ? CredentialAuthorityVerdict.Valid : CredentialAuthorityVerdict.Revoked;
        }, StringComparer.Ordinal);
    }
}
