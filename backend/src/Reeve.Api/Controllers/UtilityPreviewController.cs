using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/utility/preview")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class UtilityPreviewController(IUtilityPreviewService utilityPreviewService) : ReeveControllerBase
{
    private readonly IUtilityPreviewService utilityPreviewService = utilityPreviewService;

    [HttpPost("manual")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<ManualFormulaPreviewResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ManualFormulaPreviewResponse>> ManualPreview([FromBody] ManualFormulaPreviewRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await utilityPreviewService.ManualPreviewAsync(userId, request, cancellationToken));
    }

    [HttpPost("historical")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<HistoricalSensorPreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HistoricalSensorPreviewResponse>> HistoricalPreview([FromBody] HistoricalSensorPreviewRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await utilityPreviewService.HistoricalPreviewAsync(userId, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }
}
