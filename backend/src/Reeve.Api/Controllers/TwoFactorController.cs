using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Api.Http;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Controllers;

/// <summary>TOTP 2FA enrollment, verification, and disabling. Routes under /api/users/me/2fa/*
/// require an active session; routes under /api/auth/2fa/* do not (user is mid-login).</summary>
[ApiController]
[Route("api")]
[NoResponseCompression]
public sealed class TwoFactorController(
    ITotpService totpService,
    IAuthService authService,
    ISessionStore sessionStore,
    ITotpResetTokenService totpResetTokenService,
    IBackupCodeService backupCodeService,
    IStepUpService stepUpService,
    IPasswordHasher passwordHasher,
    ISignInMethodReader signInMethodReader,
    ReeveDbContext dbContext) : ReeveControllerBase
{
    private const string UnauthenticatedValue = "Unauthenticated";
    private const string StepUpRequiredKey = "step_up_required";

    private readonly ITotpService totpService = totpService;
    private readonly IAuthService authService = authService;
    private readonly ISessionStore sessionStore = sessionStore;
    private readonly ITotpResetTokenService totpResetTokenService = totpResetTokenService;
    private readonly IBackupCodeService backupCodeService = backupCodeService;
    private readonly IStepUpService stepUpService = stepUpService;
    private readonly IPasswordHasher passwordHasher = passwordHasher;

    private readonly ISignInMethodReader signInMethodReader = signInMethodReader;
    private readonly ReeveDbContext dbContext = dbContext;

    /// <summary>Begins TOTP enrollment: returns the secret, QR code URL, and 10 backup codes (once).
    /// Requires a step-up token for <see cref="StepUpPurpose.AddFactor"/> — those codes are themselves login credentials. Returns 409 if already confirmed.</summary>
    [HttpPost("users/me/2fa/enroll")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [EnableRateLimiting("2fa-enroll-verify")]
    [ProducesResponseType<TotpEnrollClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TotpEnrollClientResponse>> Enroll(
        [FromBody] TotpEnrollRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request?.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.AddFactor, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, StepUpRequiredKey));
        }

        try
        {
            var result = await totpService.BeginEnrollmentAsync(userId, cancellationToken: cancellationToken);
            return Ok(new TotpEnrollClientResponse(result.Secret, result.QrCodeUrl, result.BackupCodes));
        }
        catch (TotpAlreadyEnrolledException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }

    /// <summary>Verifies the TOTP code and confirms the enrollment (409 if already confirmed). This is
    /// the half that MUTATES, so the step-up token is redeemed here, not in <see cref="Enroll"/>.</summary>
    [HttpPost("users/me/2fa/verify-enrollment")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [EnableRateLimiting("2fa-enroll-verify")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> VerifyEnrollment([FromBody] TotpVerifyEnrollmentRequest request, CancellationToken cancellationToken)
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

        try
        {
            await totpService.ConfirmEnrollmentAsync(
                userId,
                request.Totp,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.AddFactor, token),
                cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (StepUpRequiredException)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, StepUpRequiredKey));
        }
        catch (TotpAlreadyEnrolledException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (TotpNotEnrolledException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (TotpEnrollmentNotConfirmedException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "enrollment_unconfirmed"));
        }
    }

    /// <summary>Returns the current 2FA status for the authenticated user. Never includes the secret.</summary>
    [HttpGet("users/me/2fa/status")]
    [SessionCookieOnly]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType<TotpStatusClientResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TotpStatusClientResponse>> GetStatus(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        var status = await totpService.GetStatusAsync(userId, cancellationToken);

        var signInMethods = await signInMethodReader.ReadAsync(userId, cancellationToken);

        return Ok(new TotpStatusClientResponse(
            status.Enrolled,
            status.Confirmed,
            status.ConfirmedAt,
            status.LastUsedAt,
            status.RemainingBackupCodes)
        {
            TwoFactorEnabled = status.TwoFactorEnabled,
            ActivePasskeys = status.ActivePasskeys,
            HasPassword = signInMethods.HasPassword,
        });
    }

    /// <summary>Disables 2FA. Requires fresh password re-entry AND a step-up token proving the SECOND
    /// factor was re-presented — a password alone is browser-saved, so it can't be the whole gate.</summary>
    [HttpDelete("users/me/2fa")]
    [SessionCookieOnly]
    [EnableRateLimiting("password-change")]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Disable([FromBody] TotpDisableRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.DisableTwoFactor, cancellationToken))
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
            await totpService.DisableAsync(
                userId,
                request.CurrentPassword,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.DisableTwoFactor, token),
                cancellationToken: cancellationToken);
            return NoContent();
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

    /// <summary>Mints ten replacement backup codes, returned ONCE and gated like <see cref="Disable"/>.
    /// The response is the only place they exist outside an Argon2id hash — never log, audit, or persist them.</summary>
    [HttpPost("users/me/2fa/backup-codes/regenerate")]
    [SessionCookieOnly]
    [EnableRateLimiting("2fa-enroll-verify")]
    [Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType<BackupCodeRegenerateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<BackupCodeRegenerateResponse>> RegenerateBackupCodes(
        [FromBody] BackupCodeRegenerateRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, UnauthenticatedValue));
        }

        if (string.IsNullOrWhiteSpace(request.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.RegenerateBackupCodes, cancellationToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, StepUpRequiredKey));
        }

        var signInMethods = await signInMethodReader.ReadAsync(userId, cancellationToken);
        if (signInMethods.HasPassword)
        {
            if (string.IsNullOrWhiteSpace(request.CurrentPassword))
            {
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "current_password_required"));
            }

            if (!await VerifyCurrentPasswordAsync(userId, request.CurrentPassword, cancellationToken))
            {
                return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid password"));
            }
        }

        try
        {
            var codes = await backupCodeService.RegenerateAsync(
                userId,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.RegenerateBackupCodes, token),
                cancellationToken: cancellationToken);
            return Ok(new BackupCodeRegenerateResponse(codes));
        }
        catch (StepUpRequiredException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, StepUpRequiredKey));
        }
        catch (NoConfirmedSecondFactorException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "no_confirmed_factor"));
        }
    }

    private async Task<bool> VerifyCurrentPasswordAsync(
        Guid userId, string currentPassword, CancellationToken cancellationToken)
    {
        var user = await dbContext.Users
            .Include(u => u.LocalCredential)
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

        return user?.LocalCredential is { } credential
            && passwordHasher.VerifyPassword(currentPassword, credential.PasswordHash);
    }

    /// <summary>Verifies the TOTP or backup code against a login challenge token; on success issues
    /// the same session cookie as direct login. Rate limited per token (5 attempts, then invalidated).</summary>
    [HttpPost("auth/2fa/verify")]
    [AllowWhenFenced]
    [AllowAnonymous]
    [EnableRateLimiting("2fa-verify")]
    [ProducesResponseType<LoginClientResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginClientResponse>> VerifyLogin([FromBody] TotpLoginVerifyRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ChallengeToken))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "challenge_token_required"));
        }

        if (string.IsNullOrWhiteSpace(request.Totp) && string.IsNullOrWhiteSpace(request.BackupCode))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "totp_or_backup_code_required"));
        }

        try
        {
            var result = await totpService.VerifyForLoginAsync(
                request.ChallengeToken,
                request.BindingVerifier,
                request.Totp,
                request.BackupCode,
                cancellationToken);

            var userId = Guid.Parse(result.UserId);

            var rotationToken = await authService.IssuePasswordRotationTokenAsync(userId, cancellationToken);
            if (rotationToken is not null)
            {
                AppendBootstrapPasswordChangeCookie(rotationToken);
                return Ok(new LoginClientResponse(true, false, null, null, null));
            }

            var userResponse = await authService.GetCurrentUserAsync(userId, cancellationToken);
            var sessionId = await sessionStore.CreateSessionAsync(
                userId,
                userResponse,
                result.Federation?.ProviderId,
                result.Federation?.RefreshToken,
                result.Federation?.AccessTokenExpiresAt,
                cancellationToken);
            AppendSessionCookie(sessionId);

            return Ok(new LoginClientResponse(false, false, null, userResponse, null)
            {
                LowBackupCodes = await authService.HasLowBackupCodesAsync(userId, cancellationToken)
            });
        }
        catch (TotpChallengeExpiredException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "challenge_expired"));
        }
        catch (TotpRateLimitedException)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, CreateProblem(StatusCodes.Status429TooManyRequests, "rate_limited"));
        }
        catch (TotpLockedException exception)
        {
            Response.Headers.RetryAfter = ((long)Math.Ceiling(exception.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, CreateProblem(StatusCodes.Status429TooManyRequests, "totp_locked"));
        }
        catch (TotpWrongCodeException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "wrong_code"));
        }
        catch (TotpBackupCodeInvalidException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "unknown_or_used_backup_code"));
        }
        catch (InvalidCredentialsException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid credentials"));
        }
    }

    /// <summary>Redeems an admin-issued one-time TOTP reset token (single-use, 30 min expiry), clearing
    /// the enrollment so the user can log in without a code. The token itself is the credential — no auth required.</summary>
    [HttpPost("auth/2fa/reset/{token}")]
    [AllowWhenFenced]
    [AllowAnonymous]
    [EnableRateLimiting("2fa-enroll-verify")]
    [ProducesResponseType<TotpResetRedeemResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> RedeemResetToken(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "reset_token_required"));
        }

        TotpResetTokenResolution resolution;
        try
        {
            resolution = await totpResetTokenService.ResolveAndConsumeAsync(token, cancellationToken);
        }
        catch (TotpResetTokenInvalidException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "invalid_or_expired_reset_token"));
        }

        await totpService.ClearEnrollmentAsync(
            resolution.TargetUserId,
            cleared =>
            [
                new AuditEntry(
                    ActorUserId: resolution.IssuedByAdminId,
                    Action: "auth.2fa.reset_link_redeemed",
                    EntityType: "User",
                    EntityId: resolution.TargetUserId,
                    Metadata: new { targetUserId = resolution.TargetUserId, hadEnrollment = cleared.HadEnrollment }),
                new AuditEntry(
                    ActorUserId: resolution.TargetUserId,
                    Action: "auth.2fa.disabled_via_reset_link",
                    EntityType: "User",
                    EntityId: resolution.TargetUserId,
                    Metadata: new { initiatedByAdminId = resolution.IssuedByAdminId }),
            ],
            cancellationToken);

        return Ok(new TotpResetRedeemResponse());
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
