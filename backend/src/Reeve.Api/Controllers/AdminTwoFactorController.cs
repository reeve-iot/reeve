using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Persistence;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Admin endpoints for TOTP 2FA management. Decorated with
/// <see cref="SessionCookieOnlyAttribute"/> so a Bearer PAT cannot escalate via this surface.</summary>
[ApiController]
[Route("api/admin/users/{userId:guid}/2fa")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class AdminTwoFactorController(
    AppAuthorizationService authorizationService,
    ReeveDbContext dbContext,
    IAuditWriter auditWriter,
    ITotpService totpService,
    ITotpResetTokenService totpResetTokenService,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly AppAuthorizationService authorizationService = authorizationService;
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly ITotpService totpService = totpService;
    private readonly ITotpResetTokenService totpResetTokenService = totpResetTokenService;
    private readonly IDeploymentCapabilities deploymentCapabilities = deploymentCapabilities;

    /// <summary>Hard-deletes the target user's TOTP enrollment. Requires <c>users.manage</c>;
    /// idempotent — returns 204 whether or not the user had a confirmed enrollment.</summary>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clear(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
            SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.UserManagement, CapabilityCaller.Actor, "Clearing a user's two-factor enrolment is refused.");

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        await totpService.ClearEnrollmentAsync(
            userId,
            cleared =>
            [
                new AuditEntry(
                    ActorUserId: actorUserId,
                    Action: "auth.2fa.admin_cleared",
                    EntityType: "User",
                    EntityId: userId,
                    Metadata: new { targetUserId = userId, hadEnrollment = cleared.HadEnrollment, wasConfirmed = cleared.WasConfirmed }),
            ],
            cancellationToken);

        return NoContent();
    }

    /// <summary>Issues a signed, single-use, 30-minute TOTP reset token, redeemable via
    /// <c>POST /api/auth/2fa/reset/{token}</c> without backup codes or DB access.</summary>
    [HttpPost("reset-link")]
    [ProducesResponseType<AdminTotpResetLinkResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> IssueResetLink(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
            SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.UserManagement, CapabilityCaller.Actor, "Issuing a two-factor reset link is refused.");

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        var hasConfirmedEnrollment = await dbContext.UserTotpEnrollments
            .AnyAsync(e => e.UserId == userId && e.ConfirmedAtUtc != null, cancellationToken);

        if (!hasConfirmedEnrollment)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, "User does not have a confirmed 2FA enrollment."));
        }

        var token = await totpResetTokenService.IssueResetTokenAsync(userId, actorUserId, cancellationToken);
        var expiresAt = DateTimeOffset.UtcNow.Add(TotpResetTokenService.TokenTtl);

        await auditWriter.WriteAsync(
            new AuditEntry(
                ActorUserId: actorUserId,
                Action: "auth.2fa.reset_link_issued",
                EntityType: "User",
                EntityId: userId,
                Metadata: new { targetUserId = userId, expiresAt }),
            cancellationToken);

        return Ok(new AdminTotpResetLinkResponse(token, expiresAt));
    }
}
