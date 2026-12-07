using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Admin read-only list and revoke (single or all) of a user's personal access tokens.
/// Session-cookie-only so a Bearer PAT can't be used to enumerate or revoke other PATs.</summary>
[ApiController]
[Route("api/admin/users/{userId:guid}/tokens")]
[SessionCookieOnly]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class AdminPersonalAccessTokensController(
    IPersonalAccessTokenService tokenService,
    AppAuthorizationService authorizationService,
    ReeveDbContext dbContext,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly IPersonalAccessTokenService tokenService = tokenService;
    private readonly AppAuthorizationService authorizationService = authorizationService;
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IDeploymentCapabilities deploymentCapabilities = deploymentCapabilities;

    /// <summary>Lists active and revoked tokens for the target user. Requires <c>users.manage</c>.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PersonalAccessTokenResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<PersonalAccessTokenResponse>>> List(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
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

        var tokens = await tokenService.ListForUserAsync(userId, cancellationToken);
        return Ok(tokens);
    }

    /// <summary>Revokes a token belonging to the target user; 404 if missing or owned by someone else.
    /// The token id is scoped to the path's userId so a stolen token id can't be cross-revoked.</summary>
    [HttpDelete("{tokenId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Revoke(Guid userId, Guid tokenId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.UserManagement, CapabilityCaller.Actor, "Revoking a user's token is refused.");

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        var revoked = await tokenService.RevokeAsync(userId, tokenId, new PatAudit(actorUserId, "auth.pat.admin_revoked"), cancellationToken);
        if (!revoked)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Token not found."));
        }

        return NoContent();
    }

    /// <summary>Revokes every active token for the target user; already-revoked ones are untouched.
    /// Returns 204 even with zero active tokens — the operation is idempotent.</summary>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeAll(Guid userId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Unauthenticated"));
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.UsersManage, cancellationToken);
            await authorizationService.EnsureCanManageTargetUserAsync(actorUserId, userId, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        deploymentCapabilities.Ensure(CapabilitySwitches.UserManagement, CapabilityCaller.Actor, "Revoking every token of a user is refused.");

        if (!await dbContext.Users.AnyAsync(u => u.Id == userId, cancellationToken))
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "User not found."));
        }

        await tokenService.RevokeAllForUserAsync(userId, new PatAudit(actorUserId, "auth.pat.admin_revoked"), cancellationToken: cancellationToken);

        return NoContent();
    }
}
