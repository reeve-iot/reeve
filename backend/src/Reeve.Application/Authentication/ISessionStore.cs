using Reeve.Contracts;

namespace Reeve.Application.Authentication;

public interface ISessionStore
{
    Task<string> CreateSessionAsync(
        Guid userId,
        CurrentUserResponse user,
        Guid? oidcProviderId = null,
        string? idpRefreshToken = null,
        DateTimeOffset? idpAccessTokenExpiresAt = null,
        CancellationToken cancellationToken = default);

    Task<bool> ReplaceIdpRefreshTokenAsync(
        string sessionId,
        string spentToken,
        string rotatedToken,
        CancellationToken cancellationToken = default);

    Task<bool> WriteIdpRefreshAsync(
        string sessionId,
        string expectedRefreshToken,
        CurrentUserResponse user,
        string? idpRefreshToken,
        DateTimeOffset? idpAccessTokenExpiresAt,
        DateTimeOffset lastOidcRoleSyncAt,
        CancellationToken cancellationToken = default);

    Task<bool> ReplaceSessionUserAsync(string sessionId, CurrentUserResponse user, CancellationToken cancellationToken = default);

    Task<bool> DeleteSessionIfRefreshTokenAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default);

    Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<SessionReadResult> GetSessionReadResultAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default);
    Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default);
    Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task RefreshSessionTtlAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default);
}

public sealed record StoredSession(
    Guid UserId,
    CurrentUserResponse User,
    DateTimeOffset CreatedAt,
    Guid? OidcProviderId = null,
    string? IdpRefreshToken = null,
    DateTimeOffset? IdpAccessTokenExpiresAt = null,
    DateTimeOffset? LastOidcRoleSyncAt = null);

public sealed record SessionReadResult(IReadOnlyDictionary<string, StoredSession> Sessions, IReadOnlySet<string> UnreadableSessionIds);
