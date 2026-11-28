using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Authentication;
using Reeve.Application.Abstractions;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Authentication;

public sealed class AlertSignInSessionStore(
    ISessionStore inner,
    IAlertSignInStateStore signInState,
    ISystemClock clock,
    ILogger<AlertSignInSessionStore> logger) : ISessionStore
{
    public async Task<string> CreateSessionAsync(Guid userId, CurrentUserResponse user, Guid? oidcProviderId = null,
        string? idpRefreshToken = null, DateTimeOffset? idpAccessTokenExpiresAt = null, CancellationToken cancellationToken = default)
    {
        var sessionId = await inner.CreateSessionAsync(userId, user, oidcProviderId, idpRefreshToken, idpAccessTokenExpiresAt, cancellationToken);
        try
        {
            await signInState.RecordSignInAsync(userId, clock.UtcNow, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recording the sign-in time for the alert bubble failed for user {UserId}.", userId);
        }

        return sessionId;
    }

    public Task<bool> ReplaceIdpRefreshTokenAsync(string sessionId, string spentToken, string rotatedToken, CancellationToken cancellationToken = default) =>
        inner.ReplaceIdpRefreshTokenAsync(sessionId, spentToken, rotatedToken, cancellationToken);

    public Task<bool> WriteIdpRefreshAsync(string sessionId, string expectedRefreshToken, CurrentUserResponse user, string? idpRefreshToken,
        DateTimeOffset? idpAccessTokenExpiresAt, DateTimeOffset lastOidcRoleSyncAt, CancellationToken cancellationToken = default) =>
        inner.WriteIdpRefreshAsync(sessionId, expectedRefreshToken, user, idpRefreshToken, idpAccessTokenExpiresAt, lastOidcRoleSyncAt, cancellationToken);

    public Task<bool> ReplaceSessionUserAsync(string sessionId, CurrentUserResponse user, CancellationToken cancellationToken = default) =>
        inner.ReplaceSessionUserAsync(sessionId, user, cancellationToken);

    public Task<bool> DeleteSessionIfRefreshTokenAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default) =>
        inner.DeleteSessionIfRefreshTokenAsync(sessionId, refreshToken, cancellationToken);

    public Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) => inner.GetSessionAsync(sessionId, cancellationToken);

    public Task<SessionReadResult> GetSessionReadResultAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default) =>
        inner.GetSessionReadResultAsync(sessionIds, cancellationToken);

    public Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.DeleteSessionAsync(sessionId, userId, cancellationToken);

    public Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default) => inner.DeleteAllUserSessionsAsync(userId, cancellationToken);

    public Task RefreshSessionTtlAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default) => inner.RefreshSessionTtlAsync(sessionId, userId, cancellationToken);
}
