using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Re-proves a second factor from an already-authenticated session for a token good for
/// five minutes, one use, one action — gates disabling 2FA, revoking a passkey, and regenerating backup codes.</summary>
[ApiController]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class StepUpController(IStepUpService stepUpService, ISystemClock systemClock) : ReeveControllerBase
{
    private const string UnauthenticatedValue = "Unauthenticated";
    private const string ChallengeTokenRequiredKey = "challenge_token_required";
    private const string ExpiredChallengeKey = "expired_challenge";

    private readonly IStepUpService stepUpService = stepUpService;

    private readonly ISystemClock systemClock = systemClock;

    private static readonly Dictionary<string, StepUpPurpose> WirePurposes =
        new Dictionary<string, StepUpPurpose>(StringComparer.Ordinal)
        {
            ["disable_2fa"] = StepUpPurpose.DisableTwoFactor,
            ["revoke_credential"] = StepUpPurpose.RevokeCredential,
            ["regenerate_backup_codes"] = StepUpPurpose.RegenerateBackupCodes,
            ["add_factor"] = StepUpPurpose.AddFactor,
            ["create_password"] = StepUpPurpose.CreatePassword,
            ["reveal_secret"] = StepUpPurpose.RevealSecret,
        };

    /// <summary>Opens a step-up challenge for one purpose and reports the factors that can answer it.</summary>
    [HttpPost("api/users/me/step-up/begin")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<StepUpBeginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<StepUpBeginResponse>> Begin(
        [FromBody] StepUpBeginRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (!TryMapPurpose(request.Purpose, out var purpose))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "unknown_purpose"));
        }

        if (string.IsNullOrWhiteSpace(request.BindingVerifier))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }

        var challenge = await stepUpService.BeginAsync(userId, purpose, request.BindingVerifier, cancellationToken);
        return Ok(new StepUpBeginResponse(challenge.ChallengeToken, challenge.AvailableMethods)
        {
            NoMethodsReason = challenge.NoMethodsReason,
        });
    }

    /// <summary>Answers a step-up challenge with a TOTP code or a backup code, minting the step-up token.
    /// The WebAuthn factor answers through the assertion endpoints instead.</summary>
    [HttpPost("api/users/me/step-up/verify")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<StepUpVerifyResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<StepUpVerifyResponse>> Verify(
        [FromBody] StepUpVerifyRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ChallengeTokenRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.Totp) && string.IsNullOrWhiteSpace(request.BackupCode))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "totp_or_backup_code_required"));
        }

        var stepUpToken = string.IsNullOrWhiteSpace(request.Totp)
            ? await stepUpService.VerifyBackupCodeAsync(
                userId, request.ChallengeToken, request.BindingVerifier, request.BackupCode!, cancellationToken)
            : await stepUpService.VerifyTotpAsync(
                userId, request.ChallengeToken, request.BindingVerifier, request.Totp, cancellationToken);

        if (stepUpToken is null)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        return Ok(new StepUpVerifyResponse(stepUpToken, systemClock.UtcNow.Add(StepUpTokenLifetime.Value)));
    }

    /// <summary>Answers a step-up challenge with the account password — the floor for an account with no
    /// second factor (refused for one that has one). Its own route, not a branch of <see cref="Verify"/>: ASP.NET Core rate-limits per endpoint, and a password check needs a tighter budget.</summary>
    [HttpPost("api/users/me/step-up/verify-password")]
    [EnableRateLimiting("step-up-password")]
    [ProducesResponseType<StepUpVerifyResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<StepUpVerifyResponse>> VerifyPassword(
        [FromBody] StepUpVerifyRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ChallengeTokenRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "password_required"));
        }

        var stepUpToken = await stepUpService.VerifyPasswordAsync(
            userId, request.ChallengeToken, request.BindingVerifier, request.Password, cancellationToken);

        if (stepUpToken is null)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
        }

        return Ok(new StepUpVerifyResponse(stepUpToken, systemClock.UtcNow.Add(StepUpTokenLifetime.Value)));
    }

    /// <summary>Fetches the WebAuthn assertion options for a step-up challenge — answered here rather
    /// than at <c>verify</c> because the ceremony needs two round trips.</summary>
    [HttpPost("api/users/me/step-up/webauthn/begin-assertion")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<WebAuthnBeginAssertionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WebAuthnBeginAssertionResponse>> BeginAssertion(
        [FromBody] WebAuthnBeginAssertionRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ChallengeTokenRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.BindingVerifier))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }

        try
        {
            var optionsJson = await stepUpService.BeginWebAuthnAsync(
                userId, request.ChallengeToken, request.BindingVerifier, cancellationToken);

            return optionsJson is null
                ? Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey))
                : Ok(new WebAuthnBeginAssertionResponse(request.ChallengeToken, optionsJson));
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, "webauthn_not_configured"));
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

    /// <summary>Answers a step-up challenge with a WebAuthn assertion, minting the step-up token.
    /// Issues no session — this proves a factor for one action, it does not sign anybody in.</summary>
    [HttpPost("api/users/me/step-up/webauthn/verify-assertion")]
    [EnableRateLimiting("2fa-step-up")]
    [ProducesResponseType<StepUpVerifyResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<StepUpVerifyResponse>> VerifyAssertion(
        [FromBody] WebAuthnVerifyAssertionRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ChallengeTokenRequiredKey));
        }

        if (string.IsNullOrWhiteSpace(request.AssertionResponseJson))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "assertion_response_required"));
        }

        if (string.IsNullOrWhiteSpace(request.BindingVerifier))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "binding_verifier_required"));
        }

        try
        {
            var stepUpToken = await stepUpService.VerifyWebAuthnAsync(
                userId, request.ChallengeToken, request.BindingVerifier, request.AssertionResponseJson, cancellationToken);

            if (stepUpToken is null)
            {
                return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, ExpiredChallengeKey));
            }

            return Ok(new StepUpVerifyResponse(stepUpToken, systemClock.UtcNow.Add(StepUpTokenLifetime.Value)));
        }
        catch (WebAuthnVerificationException ex)
            when (ex.Reason == WebAuthnVerificationException.UserVerificationRequiredReason)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Reason));
        }
        catch (WebAuthnNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblem(StatusCodes.Status503ServiceUnavailable, "webauthn_not_configured"));
        }
    }

    private static bool TryMapPurpose(string? wirePurpose, out StepUpPurpose purpose)
    {
        purpose = default;
        return !string.IsNullOrWhiteSpace(wirePurpose) && WirePurposes.TryGetValue(wirePurpose, out purpose);
    }
}
