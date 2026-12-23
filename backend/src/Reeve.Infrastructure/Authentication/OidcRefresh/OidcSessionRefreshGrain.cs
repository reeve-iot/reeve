using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication.OidcRefresh;

internal sealed partial class OidcSessionRefreshGrain(
    IApplicationScopes scopes,
    IApplicationClock clock,
    PostgresSessionStore sessions,
    SessionTokenProtector tokenProtector,
    ILogger<OidcSessionRefreshGrain> logger) : Grain, IOidcSessionRefreshGrain
{
    internal static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan SyncInterval = SessionCookieAuthenticationHandler.OidcRoleSyncTtl;

    private DateTimeOffset notBefore;

    private string Key => this.GetPrimaryKeyString();

    private DateTimeOffset Now => clock.Time.GetUtcNow();

    public async Task Refresh()
    {
        if (Now < notBefore)
        {
            return;
        }

        try
        {
            notBefore = await RefreshIfDueAsync();
        }
        catch (Exception exception)
        {
            notBefore = Now + RetryDelay;
            LogFailed(logger, exception, SessionIdFingerprint.OfKey(Key), RetryDelay.TotalSeconds);
        }
    }

    private async Task<DateTimeOffset> RefreshIfDueAsync()
    {
        await using var scope = scopes.Open();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(row => row.Key == Key);
        if (session?.IdpRefreshTokenProtected is not { } spent)
        {
            return Now + SyncInterval;
        }

        var due = (session.LastOidcRoleSyncAt ?? session.CreatedAt) + SyncInterval;
        if (Now < due)
        {
            return due;
        }

        var settings = await scope.ServiceProvider.GetRequiredService<IOidcSettingsReader>().ReadAsync();
        var provider = settings.Providers.SingleOrDefault(entry => entry.Id == session.OidcProviderId);
        if (provider is not { UseIdpRoles: true })
        {
            return Now + SyncInterval;
        }

        if (tokenProtector.Unprotect(spent) is not { } refreshToken)
        {
            LogUnreadable(logger, SessionIdFingerprint.OfKey(Key));
            return Now + SyncInterval;
        }

        var backchannel = scope.ServiceProvider.GetRequiredService<IOidcBackchannelClient>();
        var request = new OidcRefreshRequest(
            provider.Name,
            provider.Issuer,
            provider.MetadataAddress,
            provider.TokenEndpoint,
            provider.ClientId,
            provider.ClientSecret,
            refreshToken,
            provider.RolesClaimName);
        using var limit = new CancellationTokenSource(ProviderTimeout, clock.Time);
        OidcRefreshAnswer answer;
        try
        {
            answer = await backchannel.RefreshTokensAsync(request, limit.Token);
        }
        catch (OidcRefreshTokenRejectedException refusal)
        {
            await EndSessionAsync(spent, refusal);
            return Now + SyncInterval;
        }

        if (!await StoreRotatedTokenAsync(db, spent, answer))
        {
            return Now + SyncInterval;
        }

        var refreshed = await backchannel.ValidateRefreshAsync(request, answer, limit.Token);
        await OidcRoleSync.ApplyAsync(
            db, session.UserId, provider.Name, provider.RolesClaimName, refreshed.User.IdpRoles, Now, logger, CancellationToken.None);

        var syncedAt = Now;
        await db.UserSessions
            .Where(row => row.Key == Key)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.LastOidcRoleSyncAt, syncedAt));
        return syncedAt + SyncInterval;
    }

    private async Task<bool> StoreRotatedTokenAsync(ReeveDbContext db, string spent, OidcRefreshAnswer answer)
    {
        var rotated = tokenProtector.Protect(answer.RefreshToken);
        DateTimeOffset? expiresAt = answer.ExpiresIn is { } seconds ? Now.AddSeconds(seconds) : null;
        return await db.UserSessions
            .Where(row => row.Key == Key && row.IdpRefreshTokenProtected == spent)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IdpRefreshTokenProtected, rotated)
                .SetProperty(entity => entity.IdpAccessTokenExpiresAt, expiresAt)) != 0;
    }

    private async Task EndSessionAsync(string spent, OidcRefreshTokenRejectedException refusal)
    {
        if (await sessions.DeleteRefusedSessionAsync(Key, spent))
        {
            LogEnded(logger, refusal, SessionIdFingerprint.OfKey(Key));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The role sync of session {SessionFingerprint} with its identity provider failed; the session is kept and the sync is tried again after {Seconds} s.")]
    private static partial void LogFailed(ILogger logger, Exception exception, string sessionFingerprint, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The identity provider refused the refresh token of session {SessionFingerprint}; the session ended.")]
    private static partial void LogEnded(ILogger logger, Exception refusal, string sessionFingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The refresh token of session {SessionFingerprint} cannot be decrypted, so its roles are not synchronised until the user signs in again.")]
    private static partial void LogUnreadable(ILogger logger, string sessionFingerprint);
}
