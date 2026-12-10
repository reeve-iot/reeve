using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Provider answer to a step-up challenge: a forced IdP login. Identity and freshness are both
/// read only from the IdP assertion, never the caller, so a stolen session cookie can't mint a token by completing a real login as a different account.</summary>
[ApiController]
[Route("api")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class StepUpProviderController(
    IStepUpService stepUpService,
    IAuthService authService,
    ISignInMethodReader signInMethodReader,
    IAuditWriter auditWriter,
    ISystemClock systemClock) : ReeveControllerBase
{
    private const string ExpiredChallengeKey = "expired_challenge";
    private const string AuthStepUpFailureKey = "auth.step_up.failure";
    private const string ProviderKey = "provider";
    private const string IdentityMismatchKey = "identity_mismatch";

    private const string PkceCookieName = "rv_step_up_oidc";

    private const string PkceCookiePath = "/api/users/me/step-up/provider";

    private static readonly TimeSpan IdpClockSkewTolerance = TimeSpan.FromMinutes(1);

    private readonly IStepUpService stepUpService = stepUpService;
    private readonly IAuthService authService = authService;
    private readonly ISignInMethodReader signInMethodReader = signInMethodReader;
    private readonly IAuditWriter auditWriter = auditWriter;

    private readonly ISystemClock systemClock = systemClock;

    /// <summary>Opens the round trip: returns the IdP authorization URL and sets the signed PKCE payload in
    /// an HttpOnly cookie. POST-only and verifier-bound, so the mint can't be triggered by the IdP's cross-site redirect alone (CSRF).</summary>
    [HttpPost("users/me/step-up/provider/begin")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<StepUpProviderBeginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<StepUpProviderBeginResponse>> Begin(
        [FromBody] StepUpProviderBeginRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "challenge_token_required"));
        }

        if (string.IsNullOrWhiteSpace(request.BindingVerifier))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }

        StepUpProviderChallenge? challenge;
        try
        {
            challenge = await stepUpService.BeginProviderAsync(
                userId, request.ChallengeToken, request.BindingVerifier, cancellationToken);
        }
        catch (OidcProviderNotFoundException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        if (challenge is null)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        Response.Cookies.Append(PkceCookieName, challenge.SignedPkcePayload, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = PkceCookiePath,
        });

        return Ok(new StepUpProviderBeginResponse(challenge.AuthorizationUrl));
    }

    /// <summary>Completes the round trip and mints the token — but only for the account the IdP actually attested to.</summary>
    [HttpPost("users/me/step-up/provider/callback")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<StepUpVerifyResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<StepUpVerifyResponse>> Callback(
        [FromBody] StepUpProviderCallbackRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var sessionUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        if (!Request.Cookies.TryGetValue(PkceCookieName, out var signedPkce) || string.IsNullOrWhiteSpace(signedPkce))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        Response.Cookies.Delete(PkceCookieName, new CookieOptions { Path = PkceCookiePath });

        OidcStepUpState state;
        try
        {
            state = authService.ValidateStepUpState(request.State);
        }
        catch (InvalidOidcStateException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        if (state.StepUpUserId is null || state.StepUpPurpose is null || state.StepUpChallengeToken is null)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        if (sessionUserId != state.StepUpUserId)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(sessionUserId, AuthStepUpFailureKey, "User", sessionUserId,
                    new { method = ProviderKey, reason = IdentityMismatchKey, stage = "state" }),
                cancellationToken);

            await auditWriter.WriteAsync(
                new AuditEntry(state.StepUpUserId.Value, AuthStepUpFailureKey, "User", state.StepUpUserId.Value,
                    new { method = ProviderKey, reason = IdentityMismatchKey, stage = "state", scope = "sealed_user" }),
                cancellationToken);

            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, IdentityMismatchKey));
        }

        StepUpProviderAssertion exchanged;
        try
        {
            exchanged = await authService.ExchangeStepUpCodeAsync(
                request.State, signedPkce, request.Code, cancellationToken);
        }
        catch (Exception exception) when (
            exception is InvalidOidcStateException or
            InvalidOidcCallbackException or
            OidcProviderNotFoundException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        var snapshot = await signInMethodReader.ReadAsync(sessionUserId, cancellationToken);
        var matches = snapshot.Providers.Any(link =>
            string.Equals(link.Issuer, exchanged.Issuer, StringComparison.Ordinal) &&
            string.Equals(link.Subject, exchanged.Subject, StringComparison.Ordinal));

        if (!matches)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(sessionUserId, AuthStepUpFailureKey, "User", sessionUserId,
                    new { method = ProviderKey, reason = IdentityMismatchKey, issuer = exchanged.Issuer }),
                cancellationToken);
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, IdentityMismatchKey));
        }

        if (exchanged.AuthenticatedAtUtc is not { } authenticatedAt)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(sessionUserId, AuthStepUpFailureKey, "User", sessionUserId,
                    new
                    {
                        method = ProviderKey,
                        reason = "stale_reauthentication",
                        detail = "auth_time_absent",
                        issuer = exchanged.Issuer,
                    }),
                cancellationToken);
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        if (authenticatedAt < state.IssuedAtUtc - IdpClockSkewTolerance)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(sessionUserId, AuthStepUpFailureKey, "User", sessionUserId,
                    new
                    {
                        method = ProviderKey,
                        reason = "stale_reauthentication",
                        detail = "auth_time_stale",
                        issuer = exchanged.Issuer,
                        authenticatedAtUtc = authenticatedAt,
                        ceremonyBegunAtUtc = state.IssuedAtUtc,
                    }),
                cancellationToken);
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        var token = await stepUpService.MintAfterProviderProofAsync(
            sessionUserId,
            state.ProviderId,
            state.StepUpPurpose,
            state.StepUpChallengeToken,
            request.BindingVerifier,
            cancellationToken);

        if (token is null)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        return Ok(new StepUpVerifyResponse(token, systemClock.UtcNow.Add(StepUpTokenLifetime.Value)));
    }
}
