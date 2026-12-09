using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Abstractions;
using Reeve.Application.Security;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/admin/egress")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class EgressSecurityController(IEgressSecurityService egressService, ISystemClock clock) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IEgressSecurityService egressService = egressService;
    private readonly ISystemClock clock = clock;

    [HttpGet("allowlist")]
    public async Task<ActionResult<IReadOnlyList<EgressAllowlistEntryResponse>>> GetAllowlist(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            return Ok(await egressService.GetAllowlistAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("allowlist")]
    public async Task<ActionResult<IReadOnlyList<EgressAllowlistEntryResponse>>> AddAllowlist(
        [FromBody] CreateEgressAllowlistRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            return Ok(await egressService.AddAllowlistAsync(userId, request, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPatch("allowlist/{id:guid}")]
    public async Task<ActionResult<EgressAllowlistEntryResponse>> UpdateAllowlist(
        Guid id, [FromBody] UpdateEgressAllowlistEntryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            return Ok(await egressService.UpdateAllowlistEntryAsync(userId, id, request, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
        catch (EgressAllowlistEntryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Allowlist entry not found."));
        }
    }

    [HttpDelete("allowlist/{id:guid}")]
    public async Task<IActionResult> DeleteAllowlist(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            var result = await egressService.DeleteAllowlistEntryAsync(userId, id, cancellationToken);
            return result switch
            {
                DeleteEgressResult.Deleted => NoContent(),
                _ => NotFound(CreateProblem(StatusCodes.Status404NotFound, "Allowlist entry not found.")),
            };
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("allowlist/unblock")]
    public async Task<IActionResult> Unblock([FromBody] UnblockEgressRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            var result = await egressService.UnblockAsync(userId, request, cancellationToken);
            switch (result.Outcome)
            {
                case UnblockOutcome.Created:
                    return Ok(result.Entry);
                case UnblockOutcome.EventNotFound:
                    return NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Message ?? "Blocked egress event not found."));
                case UnblockOutcome.NotFixable:
                    return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, "egress_not_fixable", result.Message ?? "Not fixable by allowlisting."));
                case UnblockOutcome.PluginGrantRequired:
                    var problem = CreateProblemWithCode(StatusCodes.Status409Conflict, "egress_plugin_grant_required", result.Message ?? "Plugin grant required.");
                    problem.Extensions["pluginTypeId"] = result.PluginTypeId;
                    problem.Extensions["pluginInstanceId"] = result.PluginInstanceId;
                    return Conflict(problem);
                default:
                    return StatusCode(StatusCodes.Status500InternalServerError);
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("blocked")]
    public async Task<ActionResult<PaginatedBlockedEgressResponse>> GetBlocked(
        [FromQuery] BlockedEgressFilter filter, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            return Ok(await egressService.GetBlockedAsync(userId, filter, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("blocked/export.csv")]
    public async Task<IActionResult> ExportBlockedCsv([FromQuery] BlockedEgressFilter filter, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        try
        {
            await egressService.ExportBlockedAsCsvAsync(userId, filter, () =>
            {
                var timestamp = clock.UtcNow.ToString("yyyyMMdd_HHmmss");
                Response.ContentType = "text/csv";
                Response.Headers.ContentDisposition = $"attachment; filename=\"blocked-egress_{timestamp}.csv\"";
                return Response.Body;
            }, cancellationToken);
            return new EmptyResult();
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }
}
