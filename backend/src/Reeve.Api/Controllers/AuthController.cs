using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Api.Http;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Controllers;

/// <summary>Provides authentication and session management functionality.</summary>
[ApiController]
[Route("api/auth")]
[AllowWhenFenced]
[NoResponseCompression]
public sealed partial class AuthController(
    IAuthService authService,
    ISessionStore sessionStore,
    IAuditWriter auditWriter,
    ISafeModeState safeModeState,
    IOidcHandoffStore oidcHandoffStore,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private const string UnauthenticatedValue = "Unauthenticated";
    private const string ApiAuthOidcPath = "/api/auth/oidc";
    private const string OidcStateKey = "oidc_state";
    private const string OidcPkceKey = "oidc_pkce";

    private readonly IAuthService authService = authService;
    private readonly ISessionStore sessionStore = sessionStore;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly ISafeModeState safeModeState = safeModeState;
    private readonly IOidcHandoffStore oidcHandoffStore = oidcHandoffStore;
    private readonly IDeploymentCapabilities deploymentCapabilities = deploymentCapabilities;

    private ObjectResult OidcDisabledInSafeMode()
    {
        return StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            CreateProblem(StatusCodes.Status503ServiceUnavailable, "OIDC is disabled while the host is running in safe mode."));
    }

    /// <summary>Authenticates a user and creates a new session.</summary>
    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<LoginClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginClientResponse>> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await authService.LoginAsync(request, HttpContext.Connection.RemoteIpAddress, cancellationToken);
            if (response.RequiresPasswordChange && response.ChangePasswordToken is not null)
            {
                AppendBootstrapPasswordChangeCookie(response.ChangePasswordToken);
                return Ok(new LoginClientResponse(true, false, null, null, null));
            }

            if (response.TotpChallengeToken is not null)
            {
                return Ok(new LoginClientResponse(false, true, response.TotpChallengeToken, null, response.AvailableMethods));
            }

            var user = response.Session!.User;
            var sessionId = await sessionStore.CreateSessionAsync(user.Id, user, cancellationToken: cancellationToken);
            AppendSessionCookie(sessionId);

            return Ok(new LoginClientResponse(false, false, null, user, null));
        }
        catch (LoginAddressBlockedException exception)
        {
            Response.Headers.RetryAfter = ((long)Math.Ceiling(exception.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, CreateProblem(StatusCodes.Status429TooManyRequests, exception.Message));
        }
        catch (InvalidCredentialsException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid credentials"));
        }
        catch (LocalLoginDisabledException exception)
        {
            await auditWriter.WriteAsync(new AuditEntry(null, "auth.login.failed", "User", null, new { request.UserName, Reason = "Local login disabled" }), cancellationToken);
            return ForbiddenFromPermission(exception);
        }
        catch (TwoFactorBindingRequiredException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }
    }

    /// <summary>Changes the password for a bootstrap account.</summary>
    [HttpPost("change-bootstrap-password")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<CurrentUserResponse>> ChangeBootstrapPassword([FromBody] ChangeBootstrapPasswordRequest request, CancellationToken cancellationToken)
    {
        var bootstrapToken = Request.Cookies["reeve_bootstrap"];
        if (string.IsNullOrWhiteSpace(bootstrapToken))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        try
        {
            var authSession = await authService.ChangeBootstrapPasswordAsync(bootstrapToken, request.CurrentPassword, request.NewPassword, cancellationToken);
            Response.Cookies.Delete("reeve_bootstrap");

            await sessionStore.DeleteAllUserSessionsAsync(authSession.User.Id, cancellationToken);

            var sessionId = await sessionStore.CreateSessionAsync(authSession.User.Id, authSession.User, cancellationToken: cancellationToken);
            AppendSessionCookie(sessionId);

            await auditWriter.WriteAsync(new AuditEntry(authSession.User.Id, "auth.password.changed", "User", authSession.User.Id), cancellationToken);

            return Ok(authSession.User);
        }
        catch (InvalidBootstrapPasswordChangeTokenException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }
        catch (InvalidCredentialsException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid credentials"));
        }
        catch (BootstrapPasswordChangeNotRequiredException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (PasswordPolicyViolationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    /// <summary>Gets a list of available OIDC identity providers.</summary>
    [HttpGet("oidc/providers")]
    [ProducesResponseType<IReadOnlyCollection<OidcProviderSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<OidcProviderSummaryResponse>>> GetOidcProviders(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return Ok(Array.Empty<OidcProviderSummaryResponse>());
        }
        return Ok(await authService.GetOidcProvidersAsync(cancellationToken));
    }

    /// <summary>Gets available login options, including OIDC providers and local login status.</summary>
    [HttpGet("login-options")]
    [ProducesResponseType<LoginOptionsResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<LoginOptionsResponse>> GetLoginOptions(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return Ok(new LoginOptionsResponse(true, []));
        }
        return Ok(await authService.GetLoginOptionsAsync(cancellationToken));
    }

    /// <summary>Initiates an OIDC authentication challenge.</summary>
    [HttpPost("oidc/challenge")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<OidcChallengeClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<OidcChallengeClientResponse>> CreateOidcChallenge([FromBody] OidcChallengeRequest request, CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, "OIDC is disabled while the host is running in safe mode."));
        }
        try
        {
            var response = await authService.CreateOidcChallengeAsync(request, cancellationToken);
            var cookieOptions = new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = ApiAuthOidcPath,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            };
            Response.Cookies.Append(OidcStateKey, response.State, cookieOptions);
            Response.Cookies.Append(OidcPkceKey, response.SignedPkcePayload, new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = ApiAuthOidcPath,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            });
            return Ok(new OidcChallengeClientResponse(response.ProviderId, response.AuthorizationUrl));
        }
        catch (OidcProviderNotFoundException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidOidcCallbackException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    /// <summary>Starts an OIDC sign-in for a native client by bouncing the system browser at the IdP —
    /// the app's cookie jar and the browser's never meet, so this sets the state/PKCE cookies where the callback expects them, and 302s so the browser follows.</summary>
    [HttpGet("oidc/start")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> StartOidc(
        [FromQuery] Guid providerId,
        [FromQuery] string? client,
        [FromQuery] string? bindingChallenge,
        CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return OidcDisabledInSafeMode();
        }

        if (!string.Equals(client, NativeOidcDefaults.NativeClient, StringComparison.Ordinal))
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                "This endpoint serves the native sign-in flow only."));
        }

        if (bindingChallenge is null || !NativeBindingChallengePattern().IsMatch(bindingChallenge))
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                "A valid bindingChallenge is required."));
        }

        try
        {
            var response = await authService.CreateNativeOidcChallengeAsync(
                new OidcChallengeRequest(providerId), bindingChallenge, cancellationToken);

            var cookieOptions = new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = ApiAuthOidcPath,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            };
            Response.Cookies.Append(OidcStateKey, response.State, cookieOptions);
            Response.Cookies.Append(OidcPkceKey, response.SignedPkcePayload, new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = ApiAuthOidcPath,
                Expires = DateTimeOffset.UtcNow.AddMinutes(10)
            });

            return Redirect(response.AuthorizationUrl);
        }
        catch (OidcProviderNotFoundException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidOidcCallbackException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial System.Text.RegularExpressions.Regex NativeBindingChallengePattern();

    private bool WantsHtml() =>
        Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>Handles the callback from an OIDC identity provider.</summary>
    [HttpGet("oidc/callback")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<OidcCallbackResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> OidcCallback([FromQuery] OidcCallbackQuery query, CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return OidcDisabledInSafeMode();
        }
        try
        {
            if (!Request.Cookies.TryGetValue(OidcStateKey, out var storedState) || storedState != query.State)
            {
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Invalid OIDC state (CSRF detected or session expired)"));
            }

            if (!Request.Cookies.TryGetValue(OidcPkceKey, out var signedPkce) || string.IsNullOrWhiteSpace(signedPkce))
            {
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Missing PKCE cookie (session expired)"));
            }

            var expiredOptions = new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = ApiAuthOidcPath,
            };
            Response.Cookies.Delete(OidcStateKey, expiredOptions);
            Response.Cookies.Delete(OidcPkceKey, expiredOptions);

            var callbackResponse = await authService.HandleOidcCallbackAsync(query, signedPkce, cancellationToken);

            if (callbackResponse.NativeClient)
            {
                var nativeRedirectUri =
                    NativeOidcDefaults.CallbackUri +
                    $"?handoff={Uri.EscapeDataString(callbackResponse.NativeHandoffToken!)}";

                if (WantsHtml())
                {
                    return Redirect(nativeRedirectUri);
                }

                return Ok(new OidcNativeRedirectResponse(nativeRedirectUri));
            }

            if (callbackResponse.TotpChallengeToken is not null)
            {
                if (WantsHtml())
                {
                    var frontendUrl = await authService.GetCallbackBaseUrlAsync(cancellationToken);

                    var availableMethods = callbackResponse.AvailableMethods ?? Array.Empty<string>();
                    var methodQuery = string.Concat(availableMethods.Select(
                        method => $"&method={Uri.EscapeDataString(method)}"));

                    return Redirect($"{frontendUrl.TrimEnd('/')}/login?challengeToken={Uri.EscapeDataString(callbackResponse.TotpChallengeToken)}{methodQuery}");
                }

                return Ok(new LoginClientResponse(false, true, callbackResponse.TotpChallengeToken, null, callbackResponse.AvailableMethods));
            }

            var sessionId = await sessionStore.CreateSessionAsync(
                callbackResponse.User.Id,
                callbackResponse.User,
                callbackResponse.OidcProviderId,
                callbackResponse.IdpRefreshToken,
                callbackResponse.IdpAccessTokenExpiresAt,
                cancellationToken);
            AppendSessionCookie(sessionId);

            if (WantsHtml())
            {
                var frontendUrl = await authService.GetCallbackBaseUrlAsync(cancellationToken);
                return Redirect($"{frontendUrl.TrimEnd('/')}/app/dashboard");
            }

            return Ok(callbackResponse);
        }
        catch (OidcProviderNotFoundException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidOidcStateException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidOidcCallbackException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (TwoFactorBindingRequiredException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }
    }

    /// <summary>Redeems a one-time native sign-in hand-off for a session cookie, or a pending 2FA
    /// challenge. Safe because the hand-off is single-use, short-lived, and bound to a verifier that never left the app; every failure answers 401 alike to avoid an oracle.</summary>
    [HttpPost("oidc/native-exchange")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<LoginClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ExchangeNativeOidcHandoff([FromBody] OidcNativeExchangeRequest request, CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return OidcDisabledInSafeMode();
        }

        OidcHandoffTicket ticket;
        try
        {
            ticket = await oidcHandoffStore.ResolveAndConsumeAsync(request.Handoff, request.BindingVerifier, cancellationToken);
        }
        catch (OidcHandoffInvalidException)
        {
            return Unauthorized(CreateProblemWithCode(
                StatusCodes.Status401Unauthorized,
                "handoff_invalid",
                "The sign-in hand-off is invalid, expired, or has already been used."));
        }

        if (ticket.TotpChallengeToken is not null)
        {
            return Ok(new LoginClientResponse(
                false, true, ticket.TotpChallengeToken, null, ticket.AvailableMethods));
        }

        var user = await authService.GetCurrentUserAsync(ticket.UserId, cancellationToken);
        var sessionId = await sessionStore.CreateSessionAsync(
            ticket.UserId,
            user,
            ticket.OidcProviderId,
            ticket.IdpRefreshToken,
            ticket.IdpAccessTokenExpiresAt,
            cancellationToken);
        AppendSessionCookie(sessionId);

        return Ok(new LoginClientResponse(false, false, null, user, null));
    }

    /// <summary>Terminates all sessions for the current user.</summary>
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [HttpPost("logout/all")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> LogoutAll(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.AccountSelfService, CapabilityCaller.Actor, "Signing out every session is refused.");

        await sessionStore.DeleteAllUserSessionsAsync(userId, cancellationToken);
        Response.Cookies.Delete(SessionCookieDefaults.CookieName);
        await authService.LogoutAsync(userId, cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "auth.token.revoked", "User", userId, new { All = true }), cancellationToken);

        return NoContent();
    }

    /// <summary>Terminates the current session for the user.</summary>
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (Request.Cookies.TryGetValue(SessionCookieDefaults.CookieName, out var sessionId) && !string.IsNullOrWhiteSpace(sessionId))
        {
            await sessionStore.DeleteSessionAsync(sessionId, userId, cancellationToken);
        }

        Response.Cookies.Delete(SessionCookieDefaults.CookieName);
        await authService.LogoutAsync(userId, cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "auth.token.revoked", "User", userId, new { All = false }), cancellationToken);

        return NoContent();
    }

    /// <summary>Gets the details of the currently authenticated user.</summary>
    [Authorize(Policy = AuthorizationPolicies.AccessToken)]
    [HttpGet("me")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentUserResponse>> Me(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var response = await authService.GetCurrentUserAsync(userId, cancellationToken);
        return Ok(response);
    }

    private void AppendSessionCookie(string sessionId)
    {
        Response.Cookies.Append(SessionCookieDefaults.CookieName, sessionId, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UtcNow + SessionCookieAuthenticationHandler.CookieLifetime
        });
    }
}
