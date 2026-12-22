using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Api.Http;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Controllers;

/// <summary>WebAuthn (FIDO2) endpoints: <c>/api/users/me/2fa/webauthn/*</c> needs a session, <c>/api/auth/2fa/webauthn/*</c>
/// (login) does not. The RP ID always comes from configuration, never the request Host header.</summary>
[ApiController]
[Route("api")]
[NoResponseCompression]
public sealed class WebAuthnController(
    IWebAuthnService webAuthnService,
    IStepUpService stepUpService,
    IAuthService authService,
    ISignInMethodReader signInMethodReader,
    ISessionStore sessionStore) : ReeveControllerBase
{
    private const string UnauthenticatedValue = "Unauthenticated";
    private const string StepUpRequiredKey = "step_up_required";
    private const string WebauthnNotConfiguredKey = "webauthn_not_configured";

    private readonly IWebAuthnService webAuthnService = webAuthnService;
    private readonly IStepUpService stepUpService = stepUpService;
    private readonly IAuthService authService = authService;

    private readonly ISignInMethodReader signInMethodReader = signInMethodReader;
    private readonly ISessionStore sessionStore = sessionStore;

    /// <summary>Begins a passkey enrolment. Requires a step-up token (<see cref="StepUpPurpose.AddFactor"/>) —
    /// without it a stolen session cookie could register the attacker's own passkey, surviving a password change.</summary>
    [HttpPost("users/me/2fa/webauthn/begin-enrollment")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [EnableRateLimiting("2fa-webauthn-enroll-verify")]
    [ProducesResponseType<WebAuthnBeginEnrollmentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WebAuthnBeginEnrollmentResponse>> BeginEnrollment(
        [FromBody] WebAuthnBeginEnrollmentRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.AddFactor, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, StepUpRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.FriendlyName))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "friendly_name_required"));
        }

        try
        {
            var result = await webAuthnService.BeginEnrollmentAsync(userId, request.FriendlyName, cancellationToken: cancellationToken);
            return Ok(new WebAuthnBeginEnrollmentResponse(result.EnrollmentChallengeToken, result.OptionsJson));
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, WebauthnNotConfiguredKey));
        }
        catch (ArgumentException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "friendly_name_invalid"));
        }
    }

    /// <summary>Finishes a passkey enrolment and writes the credential row — the half that MUTATES, so this
    /// is where the step-up token is REDEEMED. Gating only begin-enrolment would leave the hole open.</summary>
    [HttpPost("users/me/2fa/webauthn/finish-enrollment")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [EnableRateLimiting("2fa-webauthn-enroll-verify")]
    [ProducesResponseType<WebAuthnFinishEnrollmentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WebAuthnFinishEnrollmentResponse>> FinishEnrollment(
        [FromBody] WebAuthnFinishEnrollmentRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.AddFactor, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, StepUpRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "challenge_token_required"));
        }

        if (string.IsNullOrWhiteSpace(request.AttestationResponseJson))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "attestation_response_required"));
        }

        try
        {
            var result = await webAuthnService.FinishEnrollmentAsync(
                userId,
                request.ChallengeToken,
                request.AttestationResponseJson,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.AddFactor, token),
                cancellationToken: cancellationToken);
            return Ok(new WebAuthnFinishEnrollmentResponse(
                result.Credential.Id,
                result.Credential.FriendlyName,
                result.Credential.Transports,
                result.Credential.CreatedAt,
                result.Credential.LastUsedAt,
                result.Credential.AaGuid,
                result.BackupCodes));
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, WebauthnNotConfiguredKey));
        }
        catch (StepUpRequiredException)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, StepUpRequiredKey));
        }
        catch (WebAuthnVerificationException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Reason));
        }
    }

    [HttpGet("users/me/2fa/webauthn/credentials")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType<IReadOnlyList<WebAuthnCredentialResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<WebAuthnCredentialResponse>>> GetCredentials(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var credentials = await webAuthnService.GetUserCredentialsAsync(userId, cancellationToken);
        return Ok(credentials.Select(c => new WebAuthnCredentialResponse(
            c.Id,
            c.FriendlyName,
            c.Transports,
            c.CreatedAt,
            c.LastUsedAt,
            c.AaGuid)).ToList());
    }

    [HttpPatch("users/me/2fa/webauthn/credentials/{credentialId:guid}")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType<WebAuthnCredentialResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WebAuthnCredentialResponse>> RenameCredential(
        Guid credentialId,
        [FromBody] WebAuthnRenameCredentialRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.FriendlyName))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "friendly_name_required"));
        }

        try
        {
            var result = await webAuthnService.RenameCredentialAsync(userId, credentialId, request.FriendlyName, cancellationToken: cancellationToken);
            return Ok(new WebAuthnCredentialResponse(
                result.Id,
                result.FriendlyName,
                result.Transports,
                result.CreatedAt,
                result.LastUsedAt,
                result.AaGuid));
        }
        catch (WebAuthnCredentialNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "credential_not_found"));
        }
        catch (ArgumentException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "friendly_name_invalid"));
        }
    }

    [HttpDelete("users/me/2fa/webauthn/credentials/{credentialId:guid}")]
    [SessionCookieOnly]
    [EnableRateLimiting("password-change")]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeCredential(
        Guid credentialId,
        [FromBody] WebAuthnRevokeCredentialRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.RevokeCredential, cancellationToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, StepUpRequiredKey));
        }

        var signInMethods = await signInMethodReader.ReadAsync(userId, cancellationToken);
        if (signInMethods.HasPassword && string.IsNullOrWhiteSpace(request.CurrentPassword))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "current_password_required"));
        }

        try
        {
            await webAuthnService.RevokeCredentialAsync(
                userId,
                credentialId,
                request.CurrentPassword,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.RevokeCredential, token),
                cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (WebAuthnCredentialNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "credential_not_found"));
        }
        catch (InvalidCredentialsException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid password"));
        }
        catch (StepUpRequiredException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, StepUpRequiredKey));
        }
    }

    [HttpPost("auth/2fa/webauthn/begin-assertion")]
    [AllowWhenFenced]
    [AllowAnonymous]
    [EnableRateLimiting("2fa-webauthn-verify")]
    [ProducesResponseType<WebAuthnBeginAssertionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WebAuthnBeginAssertionResponse>> BeginAssertion(
        [FromBody] WebAuthnBeginAssertionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "challenge_token_required"));
        }

        try
        {
            var result = await webAuthnService.BeginAssertionAsync(
                request.ChallengeToken, request.BindingVerifier, cancellationToken: cancellationToken);
            return Ok(new WebAuthnBeginAssertionResponse(result.AssertionChallengeToken, result.OptionsJson));
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, WebauthnNotConfiguredKey));
        }
        catch (WebAuthnVerificationException ex) when (ex.Reason == "rate_limited")
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, CreateProblem(StatusCodes.Status429TooManyRequests, ex.Reason));
        }
        catch (WebAuthnVerificationException ex)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ex.Reason));
        }
    }

    [HttpPost("auth/2fa/webauthn/verify-assertion")]
    [AllowWhenFenced]
    [AllowAnonymous]
    [EnableRateLimiting("2fa-webauthn-verify")]
    [ProducesResponseType<LoginClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<LoginClientResponse>> VerifyAssertion(
        [FromBody] WebAuthnVerifyAssertionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "challenge_token_required"));
        }

        if (string.IsNullOrWhiteSpace(request.AssertionResponseJson))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "assertion_response_required"));
        }

        try
        {
            var result = await webAuthnService.VerifyAssertionAsync(
                request.ChallengeToken, request.BindingVerifier, request.AssertionResponseJson, cancellationToken: cancellationToken);

            var rotationToken = await authService.IssuePasswordRotationTokenAsync(result.UserId, cancellationToken);
            if (rotationToken is not null)
            {
                AppendBootstrapPasswordChangeCookie(rotationToken);
                return Ok(new LoginClientResponse(true, false, null, null, null));
            }

            var userResponse = await authService.GetCurrentUserAsync(result.UserId, cancellationToken);
            var sessionId = await sessionStore.CreateSessionAsync(
                result.UserId,
                userResponse,
                result.Federation?.ProviderId,
                result.Federation?.RefreshToken,
                result.Federation?.AccessTokenExpiresAt,
                cancellationToken);
            AppendSessionCookie(sessionId);

            return Ok(new LoginClientResponse(false, false, null, userResponse, null)
            {
                LowBackupCodes = await authService.HasLowBackupCodesAsync(result.UserId, cancellationToken)
            });
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, WebauthnNotConfiguredKey));
        }
        catch (WebAuthnVerificationException ex) when (ex.Reason == "rate_limited")
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, CreateProblem(StatusCodes.Status429TooManyRequests, ex.Reason));
        }
        catch (WebAuthnVerificationException ex)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ex.Reason));
        }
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
