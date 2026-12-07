using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Plugins;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Keyed on the plugin TYPE, which is the grant's own identity: one answer per type however many
/// instances exist, and a readable one while it has none.</summary>
[ApiController]
[Route("api/plugins/types/{pluginTypeId}/permissions")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginPermissionsController(
    IPluginPermissionsService permissionsService) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<PluginPermissionsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginPermissionsResponse>> Get(
        string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        try
        {
            return Ok(await permissionsService.GetPermissionsAsync(userId, pluginTypeId, cancellationToken));
        }
        catch (PluginTypeNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin type not found"));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpPut]
    [ProducesResponseType<PluginPermissionsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPermissionsResponse>> Update(
        string pluginTypeId,
        [FromBody] UpdatePluginPermissionsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        try
        {
            return Ok(await permissionsService.UpdatePermissionsAsync(userId, pluginTypeId, request, cancellationToken: cancellationToken));
        }
        catch (PluginRequiredPermissionsWithheldException ex)
        {
            var problem = CreateProblemWithCode(
                StatusCodes.Status409Conflict,
                PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
                ex.Message);
            problem.Extensions["missingRequiredCodes"] = ex.MissingCodes;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (PluginTypeNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin type not found"));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }
}
