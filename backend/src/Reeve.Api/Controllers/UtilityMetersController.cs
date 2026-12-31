using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/utility/meters")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class UtilityMetersController(IUtilityMeterService utilityMeterService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IUtilityMeterService utilityMeterService = utilityMeterService;

    [HttpGet]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<IReadOnlyCollection<UtilityMeterResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<UtilityMeterResponse>>> GetMeters(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await utilityMeterService.GetMetersAsync(userId, cancellationToken));
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<UtilityMeterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UtilityMeterResponse>> GetMeter(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await utilityMeterService.GetMeterAsync(userId, id, cancellationToken));
        }
        catch (UtilityMeterNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Utility meter not found"));
        }
    }

    [HttpPost]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<UtilityMeterResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UtilityMeterResponse>> CreateMeter([FromBody] CreateUtilityMeterRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var result = await utilityMeterService.CreateMeterAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetMeter), new { id = result.Id }, result);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UtilityMeterSourceBeingDeletedException exception)
        {
            var problem = CreateProblem(StatusCodes.Status409Conflict, exception.Message);
            problem.Extensions["reason"] = UtilityMeterSourceBeingDeletedException.Reason;
            return Conflict(problem);
        }
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<UtilityMeterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UtilityMeterResponse>> UpdateMeter(Guid id, [FromBody] UpdateUtilityMeterRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await utilityMeterService.UpdateMeterAsync(userId, id, request, cancellationToken));
        }
        catch (UtilityMeterNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Utility meter not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UtilityMeterSourceBeingDeletedException exception)
        {
            var problem = CreateProblem(StatusCodes.Status409Conflict, exception.Message);
            problem.Extensions["reason"] = UtilityMeterSourceBeingDeletedException.Reason;
            return Conflict(problem);
        }
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteMeter(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await utilityMeterService.DeleteMeterAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (UtilityMeterNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Utility meter not found"));
        }
    }

    [HttpGet("main-devices")]
    [ProducesResponseType<MainMeterDevicesResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<MainMeterDevicesResponse>> GetMainMeterDevices(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var answer = await utilityMeterService.GetMainMeterDevicesAsync(userId, cancellationToken);
        return Ok(User.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.DevicesView) ? answer : answer with { Mains = [] });
    }

    [HttpGet("available-properties")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<IReadOnlyCollection<AvailableMeterPropertyResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<AvailableMeterPropertyResponse>>> GetAvailableProperties(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await utilityMeterService.GetAvailablePropertiesAsync(userId, cancellationToken));
    }
}
