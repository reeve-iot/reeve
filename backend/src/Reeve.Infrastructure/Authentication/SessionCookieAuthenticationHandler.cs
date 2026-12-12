using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed partial class SessionCookieAuthenticationHandler(
    IOptionsMonitor<SessionCookieAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISessionStore sessionStore,
    IOidcRefreshLease refreshLease,
    IOidcSettingsReader oidcSettings,
    IOidcBackchannelClient oidcBackchannelClient,
    ReeveDbContext dbContext,
    SessionSlideThrottle slideThrottle,
    OidcRoleSyncGate roleSyncGate,
    IUserGrantSource grantSource) : AuthenticationHandler<SessionCookieAuthenticationOptions>(options, logger, encoder)
{
    internal static readonly TimeSpan OidcRoleSyncTtl = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

    private const string RefreshUnavailableItemKey = "reeve.oidc-refresh-unavailable";

    private const int RefreshUnavailableRetryAfterSeconds = 5;

    private readonly ISessionStore sessionStore = sessionStore;
    private readonly IOidcSettingsReader oidcSettings = oidcSettings;
    private readonly IOidcBackchannelClient oidcBackchannelClient = oidcBackchannelClient;
    private readonly ReeveDbContext dbContext = dbContext;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(SessionCookieDefaults.CookieName, out var sessionId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return AuthenticateResult.NoResult();
        }

        var session = await sessionStore.GetSessionAsync(sessionId, Context.RequestAborted);
        if (session is null)
        {
            return AuthenticateResult.Fail("Session expired or invalid.");
        }

        var (refreshFailure, refreshedSession) = await RefreshIdpRolesIfDueAsync(sessionId, session);
        if (refreshFailure is not null)
        {
            return refreshFailure;
        }

        session = refreshedSession;

        var now = TimeProvider.GetUtcNow();
        var (slideFailure, slidSession) = await SlideSessionIfDueAsync(sessionId, session, now);
        if (slideFailure is not null)
        {
            return slideFailure;
        }

        session = slidSession;

        return AuthenticateResult.Success(CreateTicket(sessionId, session));
    }

    private async Task<(AuthenticateResult? Failure, StoredSession Session)> RefreshIdpRolesIfDueAsync(string sessionId, StoredSession session)
    {
        if (session.OidcProviderId is { } providerId && session.IdpAccessTokenExpiresAt <= DateTimeOffset.UtcNow
            && !string.IsNullOrWhiteSpace(session.IdpRefreshToken))
        {
            var syncAge = session.LastOidcRoleSyncAt.HasValue
                ? DateTimeOffset.UtcNow - session.LastOidcRoleSyncAt.Value
                : TimeSpan.MaxValue;
            var roleSyncRecentlyDone = syncAge < OidcRoleSyncTtl;

            OidcProviderConfig? provider = null;
            if (!roleSyncRecentlyDone && !roleSyncGate.RulesOut(providerId))
            {
                var oidc = await oidcSettings.ReadAsync(Context.RequestAborted);
                provider = oidc.Providers.SingleOrDefault(entity => entity.Id == providerId);
            }

            if (provider is { UseIdpRoles: true })
            {
                var refresh = new OidcSessionRefresh(sessionStore, refreshLease, oidcBackchannelClient, Logger, OidcSessionRefreshTimings.Default);
                var outcome = await refresh.RunAsync(
                    sessionId,
                    session,
                    new OidcRefreshRequest(
                        provider.Name,
                        provider.Issuer,
                        provider.MetadataAddress,
                        provider.TokenEndpoint,
                        provider.ClientId,
                        provider.ClientSecret,
                        session.IdpRefreshToken,
                        provider.RolesClaimName),
                    (refreshed, current, cancellationToken) => ApplyIdpRolesAsync(provider, refreshed, current, cancellationToken),
                    Context.RequestAborted);

                switch (outcome.Verdict)
                {
                    case OidcSessionRefreshVerdict.Ended:
                        return (AuthenticateResult.Fail("OIDC session ended."), session);
                    case OidcSessionRefreshVerdict.Unavailable:
                        Context.Items[RefreshUnavailableItemKey] = true;
                        return (AuthenticateResult.Fail("OIDC session refresh is unavailable."), session);
                }

                session = outcome.Session!;
            }
        }

        return (null, session);
    }

    private async Task<(AuthenticateResult? Failure, StoredSession Session)> SlideSessionIfDueAsync(
        string sessionId, StoredSession session, DateTimeOffset now)
    {
        if (slideThrottle.IsDue(sessionId, now) && await ReadGrantsAsync(sessionId, session.UserId) is { Answered: true } answer)
        {
            var synced = await SyncGrantsAsync(sessionId, session, answer.Grants);
            if (synced is null)
            {
                return (AuthenticateResult.Fail("The session's user can no longer sign in."), session);
            }

            session = synced;
            await sessionStore.RefreshSessionTtlAsync(sessionId, session.UserId, Context.RequestAborted);

            Response.Cookies.Append(SessionCookieDefaults.CookieName, sessionId, new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = now + CookieLifetime
            });

            slideThrottle.MarkSlid(sessionId, now);
        }

        return (null, session);
    }

    private AuthenticationTicket CreateTicket(string sessionId, StoredSession session)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
            new(ClaimTypes.Name, session.User.UserName),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(AuthenticationConstants.SessionIdClaim, sessionId),
        };

        foreach (var role in session.User.Roles)
        {
            claims.Add(new Claim(AuthenticationConstants.RolesClaim, role));
        }

        foreach (var permission in session.User.Permissions)
        {
            claims.Add(new Claim(AuthenticationConstants.PermissionsClaim, permission));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);

        return new AuthenticationTicket(principal, Scheme.Name);
    }

    private async Task<GrantAnswer> ReadGrantsAsync(string sessionId, Guid userId)
    {
        try
        {
            return new GrantAnswer(true, await grantSource.ReadAsync(userId, Context.RequestAborted));
        }
        catch (Exception exception) when (IsDatabaseOutage(exception))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                var sessionFingerprint = SessionIdFingerprint.Of(sessionId);
                LogSlideUnanswered(Logger, exception, sessionFingerprint);
            }

            slideThrottle.Defer(sessionId, TimeProvider.GetUtcNow());
            return new GrantAnswer(false, null);
        }
    }

    private static bool IsDatabaseOutage(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is NpgsqlException { IsTransient: true })
            {
                return true;
            }
        }

        return false;
    }

    private async Task<StoredSession?> SyncGrantsAsync(string sessionId, StoredSession session, UserGrants? grants)
    {
        if (grants is null)
        {
            await sessionStore.DeleteSessionAsync(sessionId, session.UserId, Context.RequestAborted);
            return null;
        }

        var unchanged = grants.Permissions.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(session.User.Permissions)
            && grants.Roles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(session.User.Roles);
        if (unchanged)
        {
            return session;
        }

        var refreshed = session.User with { Roles = grants.Roles, Permissions = grants.Permissions };
        if (!await sessionStore.ReplaceSessionUserAsync(sessionId, refreshed, Context.RequestAborted)
            && Logger.IsEnabled(LogLevel.Debug))
        {
            var sessionFingerprint = SessionIdFingerprint.Of(sessionId);
            LogSessionChangedDuringRefresh(Logger, sessionFingerprint);
        }

        return session with { User = refreshed };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Session {SessionFingerprint} keeps its expiry: the database could not answer its slide.")]
    private static partial void LogSlideUnanswered(ILogger logger, Exception exception, string sessionFingerprint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Session {SessionFingerprint} changed while its grants were refreshed.")]
    private static partial void LogSessionChangedDuringRefresh(ILogger logger, string sessionFingerprint);

    private readonly record struct GrantAnswer(bool Answered, UserGrants? Grants);

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items.ContainsKey(RefreshUnavailableItemKey))
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.Headers.RetryAfter = RefreshUnavailableRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        }

        return base.HandleChallengeAsync(properties);
    }

    private async Task<CurrentUserResponse> ApplyIdpRolesAsync(
        OidcProviderConfig provider,
        OidcExchangeResult refreshed,
        StoredSession session,
        CancellationToken cancellationToken)
    {
        var roles = await OidcRoleSync.ApplyAsync(
            dbContext,
            session.UserId,
            provider.Name,
            provider.RolesClaimName,
            refreshed.User.IdpRoles,
            DateTimeOffset.UtcNow,
            Logger,
            cancellationToken);

        var permissions = AuthorizationPolicyEvaluator.ResolvePermissions(roles);
        var orderedRoles = roles.Select(entity => entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        return new CurrentUserResponse(
            session.UserId,
            session.User.UserName,
            session.User.DisplayName,
            session.User.Email,
            session.User.MustChangePassword,
            orderedRoles,
            permissions);
    }
}
