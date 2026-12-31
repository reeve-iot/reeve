using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/utility/aggregation")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class UtilityAggregationController(IUtilityAggregationService utilityAggregationService) : ReeveControllerBase
{
    private readonly IUtilityAggregationService utilityAggregationService = utilityAggregationService;

    [HttpPost]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<UtilityAggregationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UtilityAggregationResponse>> Aggregate([FromBody] UtilityAggregationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await utilityAggregationService.GetAggregationAsync(userId, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    [HttpGet("/api/utility/home-use")]
    [ProducesResponseType<HomeUseResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<HomeUseResponse>> GetHomeUse([FromQuery] DateTimeOffset fromUtc, [FromQuery] DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await utilityAggregationService.GetHomeUseAsync(userId, fromUtc, toUtc, cancellationToken));
    }
}
