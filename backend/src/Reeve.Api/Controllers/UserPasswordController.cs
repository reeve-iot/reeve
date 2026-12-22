using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Self-service password change for authenticated users. Restricted to the interactive
/// cookie-session scheme so a leaked Bearer PAT cannot be used to take over the account.</summary>
[ApiController]
[Route("api/users/me")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
public sealed class UserPasswordController(
    IAuthService authService,
    ISessionStore sessionStore,
    IAuditWriter auditWriter,
    IStepUpService stepUpService) : ReeveControllerBase
{
    private readonly IAuthService authService = authService;
    private readonly ISessionStore sessionStore = sessionStore;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IStepUpService stepUpService = stepUpService;

    /// <summary>Changes the current password after re-verifying the old one. On success ALL sessions
    /// are invalidated, including this one, so a stolen cookie stops working immediately.</summary>
    [HttpPost("password")]
    [EnableRateLimiting("password-change")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (!string.Equals(request.NewPassword, request.ConfirmNewPassword, StringComparison.Ordinal))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "The new password confirmation does not match."));
        }

        try
        {
            await authService.ChangePasswordAsync(userId, request.CurrentPassword, request.NewPassword, cancellationToken: cancellationToken);

            await sessionStore.DeleteAllUserSessionsAsync(userId, cancellationToken);

            await auditWriter.WriteAsync(
                new AuditEntry(userId, "auth.password.self-service.changed", "User", userId),
                cancellationToken);

            return NoContent();
        }
        catch (InvalidCredentialsException)
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Current password is incorrect."));
        }
        catch (NoLocalCredentialException)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, "no_password_to_change"));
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

    /// <summary>Sets the first password on an account that has none (e.g. IdP-only). Takes no current
    /// password by design, so an account that already has one is refused — that would be a reset.</summary>
    [HttpPost("password/create")]
    [EnableRateLimiting("password-change")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CreatePassword(
        [FromBody] CreatePasswordRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (string.IsNullOrWhiteSpace(request?.StepUpToken)
            || !await stepUpService.TryPeekAsync(request.StepUpToken, userId, StepUpPurpose.CreatePassword, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "step_up_required"));
        }

        if (!string.Equals(request.NewPassword, request.ConfirmNewPassword, StringComparison.Ordinal))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "The new password confirmation does not match."));
        }

        try
        {
            await authService.CreatePasswordAsync(
                userId,
                request.NewPassword,
                commitGate: token => stepUpService.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.CreatePassword, token),
                cancellationToken: cancellationToken);

            await sessionStore.DeleteAllUserSessionsAsync(userId, cancellationToken);

            await auditWriter.WriteAsync(
                new AuditEntry(userId, "auth.password.self-service.created", "User", userId),
                cancellationToken);

            return NoContent();
        }
        catch (StepUpRequiredException)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "step_up_required"));
        }
        catch (PasswordAlreadySetException)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, "password_already_set"));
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
}
