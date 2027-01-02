using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/admin")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class AdminController(IAdministrationService administrationService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";
    private const string UserNotFoundMessage = "User not found";

    private readonly IAdministrationService administrationService = administrationService;

    [HttpGet("users")]
    public async Task<ActionResult<IReadOnlyCollection<AdminUserResponse>>> GetUsers(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetUsersAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("users")]
    public async Task<ActionResult<AdminUserResponse>> CreateUser([FromBody] CreateAdminUserRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.CreateUserAsync(userId, request, cancellationToken: cancellationToken));
        }
        catch (PasswordPolicyViolationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidEmailFormatException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (DuplicateEmailException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (WouldLeaveNoSignInMethodException exception)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, "would_leave_no_sign_in_method", exception.Remedy));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpDelete("users/{id:guid}")]
    public async Task<IActionResult> DeleteUser(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await administrationService.DeleteUserAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (CannotDeleteSelfException)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "cannot_delete_self", "You cannot delete your own account."));
        }
        catch (LastAdministratorException)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "last_administrator", "The last administrator cannot be deleted. Assign the Administrator role to another user first."));
        }
        catch (UserOwnsResourcesException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "user_owns_resources", exception.Message));
        }
        catch (BridgeIdentityInUseException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "matter_bridge_identity", exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}")]
    public async Task<ActionResult<AdminUserResponse>> UpdateUser(Guid id, [FromBody] UpdateAdminUserRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        if (request.Password is not null && SessionCookieOnlyAttribute.CarriesBearer(Request))
        {
            return SessionCookieOnlyAttribute.InteractiveAuthenticationRequired();
        }

        try
        {
            var updated = await administrationService.UpdateUserAsync(userId, id, request, cancellationToken: cancellationToken);
            return Ok(updated);
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (LastAdministratorException)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "last_administrator", "The last administrator cannot be disabled. Assign the Administrator role to another active user first."));
        }
        catch (BuiltInAdministratorProtectedException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "built_in_administrator", exception.Message));
        }
        catch (PasswordPolicyViolationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidEmailFormatException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (DuplicateEmailException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("roles")]
    public async Task<ActionResult<IReadOnlyCollection<AdminRoleResponse>>> GetRoles(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetRolesAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("roles")]
    public async Task<ActionResult<AdminRoleResponse>> CreateRole([FromBody] CreateAdminRoleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.CreateRoleAsync(userId, request, cancellationToken: cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpDelete("roles/{id:guid}")]
    public async Task<IActionResult> DeleteRole(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await administrationService.DeleteRoleAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (RoleNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Role not found"));
        }
        catch (RoleInUseException ex)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "role_in_use", $"This role is assigned to {ex.AssignedUserCount} user(s) and cannot be deleted. Unassign the role from all users first."));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("roles/{id:guid}")]
    public async Task<ActionResult<AdminRoleResponse>> UpdateRole(Guid id, [FromBody] UpdateAdminRoleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.UpdateRoleAsync(userId, id, request, cancellationToken: cancellationToken));
        }
        catch (RoleNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Role not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("permissions")]
    public async Task<ActionResult<IReadOnlyCollection<PermissionResponse>>> GetPermissions(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetPermissionsAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}/roles")]
    public async Task<ActionResult<AdminUserResponse>> UpdateUserRoles(Guid id, [FromBody] UpdateUserRolesRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.UpdateUserRolesAsync(userId, id, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (LastAdministratorException)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "last_administrator", "The last administrator cannot have the Administrator role removed. Assign the role to another user first."));
        }
        catch (BuiltInAdministratorProtectedException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "built_in_administrator", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>Attaches an identity provider's subject to a household account — pairs with the DELETE
    /// below as the only way to move a misattached OIDC identity between accounts.</summary>
    [HttpPost("users/{id:guid}/external-identities")]
    [SessionCookieOnly]
    public async Task<ActionResult<AdminUserResponse>> LinkExternalIdentity(Guid id, [FromBody] LinkExternalIdentityRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.LinkExternalIdentityAsync(userId, id, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (OidcProviderNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Identity provider not found"));
        }
        catch (Reeve.Application.DuplicateResourceException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (System.ComponentModel.DataAnnotations.ValidationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpDelete("users/{id:guid}/external-identities/{linkId:guid}")]
    [SessionCookieOnly]
    public async Task<ActionResult<AdminUserResponse>> UnlinkExternalIdentity(Guid id, Guid linkId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.UnlinkExternalIdentityAsync(userId, id, linkId, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (ExternalIdentityLinkNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "External identity link not found"));
        }
        catch (WouldLeaveNoSignInMethodException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, "would_leave_no_sign_in_method", exception.Remedy));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    /// <summary>What this account can actually sign in with — additive to the user routes because link
    /// rows alone can't tell a live provider link from one removed from settings.</summary>
    [HttpGet("users/{id:guid}/sign-in-methods")]
    public async Task<ActionResult<AdminSignInMethodsResponse>> GetSignInMethods(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetSignInMethodsAsync(userId, id, cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("users/{id:guid}/device-access")]
    public async Task<ActionResult<IReadOnlyCollection<UserDeviceAccessResponse>>> GetUserDeviceAccess(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetUserDeviceAccessAsync(userId, id, cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}/device-access/{deviceId:guid}")]
    public async Task<ActionResult<UserDeviceAccessResponse>> UpdateUserDeviceAccess(Guid id, Guid deviceId, [FromBody] UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.UpdateUserDeviceAccessAsync(userId, id, deviceId, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Devices.DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("users/{id:guid}/device-access/{deviceId:guid}/time-windows")]
    public async Task<ActionResult<IReadOnlyCollection<DeviceAccessTimeWindowResponse>>> GetUserDeviceTimeWindows(Guid id, Guid deviceId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetUserDeviceTimeWindowsAsync(userId, id, deviceId, cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Devices.DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}/device-access/{deviceId:guid}/time-windows")]
    public async Task<ActionResult<IReadOnlyCollection<DeviceAccessTimeWindowResponse>>> SetUserDeviceTimeWindows(Guid id, Guid deviceId, [FromBody] SetDeviceAccessTimeWindowsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.SetUserDeviceTimeWindowsAsync(userId, id, deviceId, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Devices.DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("users/{id:guid}/scene-access")]
    public async Task<ActionResult<IReadOnlyCollection<UserSceneAccessResponse>>> GetUserSceneAccess(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetUserSceneAccessAsync(userId, id, cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}/scene-access/{sceneId:guid}")]
    public async Task<ActionResult<UserSceneAccessResponse>> UpdateUserSceneAccess(Guid id, Guid sceneId, [FromBody] UpdateUserSceneAccessRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.UpdateUserSceneAccessAsync(userId, id, sceneId, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Scenes.SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scene not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("users/{id:guid}/scene-access/{sceneId:guid}/time-windows")]
    public async Task<ActionResult<IReadOnlyCollection<SceneAccessTimeWindowResponse>>> GetUserSceneTimeWindows(Guid id, Guid sceneId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetUserSceneTimeWindowsAsync(userId, id, sceneId, cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Scenes.SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scene not found"));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("users/{id:guid}/scene-access/{sceneId:guid}/time-windows")]
    public async Task<ActionResult<IReadOnlyCollection<SceneAccessTimeWindowResponse>>> SetUserSceneTimeWindows(Guid id, Guid sceneId, [FromBody] SetSceneAccessTimeWindowsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.SetUserSceneTimeWindowsAsync(userId, id, sceneId, request, cancellationToken: cancellationToken));
        }
        catch (UserNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, UserNotFoundMessage));
        }
        catch (Reeve.Application.Scenes.SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scene not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("audit")]
    public async Task<ActionResult<PaginatedAuditEntriesResponse>> GetAudit([FromQuery] AuditLogFilter filter, [FromQuery] PaginationOptions pagination, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetAuditEntriesAsync(userId, filter, pagination, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("audit/facets")]
    public async Task<ActionResult<AuditFacetsResponse>> GetAuditFacets([FromQuery] AuditFacetsFilter filter, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await administrationService.GetAuditFacetsAsync(userId, filter, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("audit/export.csv")]
    public async Task<IActionResult> ExportAuditCsv([FromQuery] AuditLogFilter filter, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");
            var fileName = $"audit-log_{timestamp}.csv";

            Response.ContentType = "text/csv";
            Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

            await administrationService.ExportAuditEntriesAsCsvAsync(userId, filter, Response.Body, cancellationToken);
            return new EmptyResult();
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }
}
