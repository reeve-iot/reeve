using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Dashboard;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/dashboards")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DashboardsController(
    IDashboardService dashboardService,
    IAuthorizationService authorizationService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IDashboardService dashboardService = dashboardService;

    [HttpGet("personal")]
    [Authorize(Policy = PermissionCodes.DashboardsView)]
    [ProducesResponseType<IReadOnlyCollection<UserDashboardResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<UserDashboardResponse>>> GetPersonalDashboards(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await dashboardService.GetUserDashboardsAsync(userId, ct));
    }

    [HttpPost("personal")]
    [Authorize(Policy = PermissionCodes.DashboardsEdit)]
    [ProducesResponseType<UserDashboardResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UserDashboardResponse>> CreatePersonalDashboard([FromBody] CreateUserDashboardRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await dashboardService.CreateUserDashboardAsync(userId, request, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPut("personal/{id:guid}")]
    [Authorize(Policy = PermissionCodes.DashboardsEdit)]
    [ProducesResponseType<UserDashboardResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserDashboardResponse>> UpdatePersonalDashboard(Guid id, [FromBody] UpdateUserDashboardRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await dashboardService.UpdateUserDashboardAsync(userId, id, request, ct));
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (DashboardAccessDeniedException ex)
        {
            return ForbiddenFromPermission(ex);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("personal/{id:guid}")]
    [Authorize(Policy = PermissionCodes.DashboardsEdit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePersonalDashboard(Guid id, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await dashboardService.DeleteUserDashboardAsync(userId, id, ct);
            return NoContent();
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (DashboardAccessDeniedException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpPost("personal/{id:guid}/publish")]
    [Authorize(Policy = PermissionCodes.DashboardsManage)]
    [ProducesResponseType<SharedDashboardResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SharedDashboardResponse>> PublishPersonalDashboard(Guid id, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await dashboardService.PublishUserDashboardAsync(userId, id, ct));
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (DashboardAccessDeniedException ex)
        {
            return ForbiddenFromPermission(ex);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpGet("shared")]
    [Authorize(Policy = PermissionCodes.DashboardsView)]
    [ProducesResponseType<IReadOnlyCollection<SharedDashboardResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<SharedDashboardResponse>>> GetSharedDashboards(CancellationToken ct)
    {
        return Ok(await dashboardService.GetSharedDashboardsAsync(ct));
    }

    [HttpPost("shared")]
    [Authorize(Policy = PermissionCodes.DashboardsManage)]
    [ProducesResponseType<SharedDashboardResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SharedDashboardResponse>> CreateSharedDashboard([FromBody] CreateSharedDashboardRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await dashboardService.CreateSharedDashboardAsync(request, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPut("shared/{id:guid}")]
    [Authorize(Policy = PermissionCodes.DashboardsManage)]
    [ProducesResponseType<SharedDashboardResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SharedDashboardResponse>> UpdateSharedDashboard(Guid id, [FromBody] UpdateSharedDashboardRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await dashboardService.UpdateSharedDashboardAsync(id, request, ct));
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("shared/{id:guid}")]
    [Authorize(Policy = PermissionCodes.DashboardsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSharedDashboard(Guid id, CancellationToken ct)
    {
        try
        {
            await dashboardService.DeleteSharedDashboardAsync(id, ct);
            return NoContent();
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
    }

    [HttpPut("shared/{id:guid}/default")]
    [Authorize(Policy = PermissionCodes.DashboardsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetDefaultSharedDashboard(Guid id, CancellationToken ct)
    {
        try
        {
            await dashboardService.SetDefaultSharedDashboardAsync(id, ct);
            return NoContent();
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
    }

    [HttpGet("tabs")]
    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [ProducesResponseType<IReadOnlyCollection<UserTabEntryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<UserTabEntryResponse>>> GetTabConfig(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var viewsShared = (await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.DashboardsView)).Succeeded;
        return Ok(await dashboardService.GetTabConfigAsync(userId, viewsShared, ct));
    }

    [HttpPut("tabs")]
    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateTabConfig([FromBody] UpdateTabConfigRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await dashboardService.UpdateTabConfigAsync(userId, request, ct);
            return NoContent();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPost("tabs/pin")]
    [Authorize(Policy = PermissionCodes.DashboardsView)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PinSharedDashboard([FromBody] PinSharedDashboardRequest request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await dashboardService.PinSharedDashboardAsync(userId, request, ct);
            return NoContent();
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("tabs/pin/{id:guid}")]
    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnpinSharedDashboard(Guid id, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await dashboardService.UnpinSharedDashboardAsync(userId, id, ct);
            return NoContent();
        }
        catch (DashboardNotFoundException ex)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
    }
}
