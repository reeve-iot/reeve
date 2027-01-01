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

    Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default);
    Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default);
    Task AnnounceUserSessionsEndedAsync(Guid userId);
    Task<bool> SlideSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}

public sealed record StoredSession(
    Guid UserId,
    string UserName,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    Guid? OidcProviderId = null,
    DateTimeOffset? LastOidcRoleSyncAt = null);
