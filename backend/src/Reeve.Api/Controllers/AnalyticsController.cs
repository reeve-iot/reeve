using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Analytics;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/analytics")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class AnalyticsController(IAnalyticsService analyticsService) : ReeveControllerBase
{
    private readonly IAnalyticsService analyticsService = analyticsService;

    [HttpGet("properties")]
    [ProducesResponseType<IReadOnlyCollection<NumericDevicePropertyResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<NumericDevicePropertyResponse>>> GetNumericProperties(
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        var properties = await analyticsService.GetNumericPropertiesAsync(userId, cancellationToken);
        return Ok(properties);
    }

    [HttpPost("chart")]
    [ProducesResponseType<HistoricalChartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HistoricalChartResponse>> GetChartData(
        [FromBody] HistoricalChartRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (request.Series is null || request.Series.Count == 0)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "At least one series is required."));
        }

        if (request.Series.Count > 10)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A maximum of 10 series is allowed per request."));
        }

        try
        {
            var result = await analyticsService.GetChartDataAsync(userId, request, cancellationToken);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPost("statistics")]
    [ProducesResponseType<StatisticsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<StatisticsResponse>> GetStatistics(
        [FromBody] StatisticsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (request.Series is null || request.Series.Count == 0)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "At least one series is required."));
        }

        if (request.Series.Count > 20)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A maximum of 20 series is allowed per request."));
        }

        try
        {
            var result = await analyticsService.GetStatisticsAsync(userId, request, cancellationToken);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }
}
