using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Infrastructure.Authentication;

public sealed partial class SessionCookieAuthenticationHandler(
    IOptionsMonitor<SessionCookieAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISessionStore sessionStore,
    IOptions<SessionOptions> sessionOptions,
    IConfigView<AccessState> access,
    IUserGrantSource grantSource,
    IOidcSessionRefresh oidcRefresh) : AuthenticationHandler<SessionCookieAuthenticationOptions>(options, logger, encoder)
{
    internal static readonly TimeSpan OidcRoleSyncTtl = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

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

        var permissions = await PermissionsOfAsync(session.UserId);
        if (permissions is null)
        {
            await sessionStore.DeleteSessionAsync(sessionId, session.UserId, Context.RequestAborted);
            return AuthenticateResult.Fail("The session's user can no longer sign in.");
        }

        var now = TimeProvider.GetUtcNow();
        if (session.OidcProviderId is not null && now - (session.LastOidcRoleSyncAt ?? session.CreatedAt) > OidcRoleSyncTtl)
        {
            oidcRefresh.Request(SessionKeys.Of(sessionId));
        }

        if (IsSlideDue(session, now))
        {
            await SlideAsync(sessionId, now);
        }

        return AuthenticateResult.Success(CreateTicket(sessionId, session, permissions));
    }

    private async Task<IReadOnlyCollection<string>?> PermissionsOfAsync(Guid userId)
    {
        if (access.TryGet()?.RoleCodesOf(userId) is { Count: > 0 } codes)
        {
            return codes;
        }

        return (await grantSource.ReadAsync(userId, Context.RequestAborted))?.Permissions;
    }

    private bool IsSlideDue(StoredSession session, DateTimeOffset now)
    {
        var settings = sessionOptions.Value;
        var slidAt = session.ExpiresAt - TimeSpan.FromDays(settings.LifetimeDays);
        return now - slidAt >= TimeSpan.FromMinutes(settings.SlideIntervalMinutes);
    }

    private async Task SlideAsync(string sessionId, DateTimeOffset now)
    {
        try
        {
            if (!await sessionStore.SlideSessionAsync(sessionId, Context.RequestAborted))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogSlideFailed(Logger, exception, SessionIdFingerprint.Of(sessionId));
            return;
        }

        Response.Cookies.Append(SessionCookieDefaults.CookieName, sessionId, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = now + CookieLifetime
        });
    }

    private AuthenticationTicket CreateTicket(string sessionId, StoredSession session, IReadOnlyCollection<string> permissions)
    {
        var claims = new List<Claim>(permissions.Count + 4)
        {
            new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
            new(ClaimTypes.Name, session.UserName),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(AuthenticationConstants.SessionIdClaim, sessionId),
        };
        claims.AddRange(permissions.Select(permission => new Claim(AuthenticationConstants.PermissionsClaim, permission)));

        return new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The expiry of session {SessionFingerprint} could not be extended.")]
    private static partial void LogSlideFailed(ILogger logger, Exception exception, string sessionFingerprint);
}
