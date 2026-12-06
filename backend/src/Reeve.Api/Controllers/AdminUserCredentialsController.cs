using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Controllers;

/// <summary>Admin credential-lifecycle endpoints (revoke PATs, clear TOTP/WebAuthn), gated by
/// <c>home.manage</c> and <see cref="SessionCookieOnlyAttribute"/> so a Bearer PAT cannot escalate here.</summary>
[ApiController]
[Route("api/admin/users/{userId:guid}")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
public sealed class AdminUserCredentialsController(
    IPersonalAccessTokenService tokenService,
    AppAuthorizationService authorizationService,
    ReeveDbContext dbContext,
    ITotpService totpService,
    IWebAuthnService webAuthnService,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly IPersonalAccessTokenService tokenService = tokenService;
    private readonly AppAuthorizationService authorizationService = authorizationService;
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ITotpService totpService = totpService;
    private readonly IWebAuthnService webAuthnService = webAuthnService;
    private readonly IDeploymentCapabilities deploymentCapabilities = deploymentCapabilities;

    /// <summary>Revokes every active PAT for the target user (idempotent) and audits
    /// <c>auth.pat.admin-revoked-all</c>.</summary>
    [HttpPost("tokens/revoke-all")]
    [ProducesResponseType<AdminRevokeAllTokensResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AdminRevokeAllTokensResponse>> RevokeAllTokens(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.HomeManage, cancellationToken);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        var revokedIds = await tokenService.RevokeAllForUserAsync(userId, new PatAudit(actorUserId, "auth.pat.admin-revoked-all"), cancellationToken: cancellationToken);

        return Ok(new AdminRevokeAllTokensResponse(revokedIds.Count));
    }

    /// <summary>Clears the target user's TOTP enrollment, forcing re-enrolment; the <c>method</c>
    /// query parameter also covers WebAuthn. Audits <c>auth.totp.admin-cleared</c>.</summary>
    [HttpPost("totp/clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> ClearTotp(Guid userId, CancellationToken cancellationToken)
    {
        return ClearMfaCredentialAsync(userId, method: "totp", cancellationToken);
    }

    /// <summary>Clears every active WebAuthn credential for the target user and returns the count.
    /// Audits <c>auth.webauthn.admin-cleared</c>.</summary>
    [HttpPost("webauthn/clear")]
    [ProducesResponseType<AdminClearWebAuthnResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AdminClearWebAuthnResponse>> ClearWebAuthn(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.HomeManage, cancellationToken);
            SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        var revokedCount = await webAuthnService.AdminClearAllAsync(userId, actorUserId, cancellationToken: cancellationToken);
        return Ok(new AdminClearWebAuthnResponse(revokedCount));
    }

    /// <summary>Generic credential-clear endpoint; the TOTP route above and any future WebAuthn
    /// route share this implementation.</summary>
    [HttpPost("credentials/{method}/clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> ClearGenericCredential(Guid userId, string method, CancellationToken cancellationToken)
    {
        return ClearMfaCredentialAsync(userId, method, cancellationToken);
    }

    private async Task<IActionResult> ClearMfaCredentialAsync(Guid userId, string method, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.HomeManage, cancellationToken);
            SelfCredentialAdministrationException.ThrowIfSelf(actorUserId, userId);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.UserManagement, CapabilityCaller.Actor, "Clearing a user's credential is refused.");

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        switch ((method ?? string.Empty).ToLowerInvariant())
        {
            case "totp":
                {
                    await totpService.ClearEnrollmentAsync(
                        userId,
                        cleared =>
                        [
                            new AuditEntry(
                                ActorUserId: actorUserId,
                                Action: "auth.totp.admin-cleared",
                                EntityType: "User",
                                EntityId: userId,
                                Metadata: new { targetUserId = userId, method = "totp", hadEnrollment = cleared.HadEnrollment, wasConfirmed = cleared.WasConfirmed }),
                        ],
                        cancellationToken);

                    return NoContent();
                }
            case "webauthn":
                {
                    await webAuthnService.AdminClearAllAsync(userId, actorUserId, cancellationToken: cancellationToken);
                    return NoContent();
                }
            default:
                return BadRequest(CreateProblem(
                    StatusCodes.Status400BadRequest,
                    $"Unsupported credential method '{method}'. Supported: 'totp', 'webauthn'."));
        }
    }
}
