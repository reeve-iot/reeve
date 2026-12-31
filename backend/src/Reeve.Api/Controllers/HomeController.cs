using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Household;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/home")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class HomeController(IHouseholdService householdService, IOnboardingService onboardingService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IHouseholdService householdService = householdService;
    private readonly IOnboardingService onboardingService = onboardingService;

    [HttpGet]
    public async Task<ActionResult<HomeResponse>> GetHome(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await householdService.GetHomeAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("location")]
    public async Task<ActionResult<HomeResponse>> UpdateLocation([FromBody] UpdateHomeLocationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await householdService.UpdateHomeLocationAsync(userId, request, cancellationToken));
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

    /// <summary>Updates household-wide home settings (time zone, coordinates). Gated on
    /// <c>home.manage</c>; an unrecognised IANA time zone id is rejected with 400.</summary>
    [HttpPut("settings")]
    public async Task<ActionResult<HomeResponse>> UpdateSettings([FromBody] UpdateHomeSettingsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await householdService.UpdateHomeSettingsAsync(userId, request, cancellationToken));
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

    /// <summary>Starts a background demo-content run (rooms/scenes/automations/dashboards) and answers at once with
    /// its id, the recovery path when onboarding's run failed. A call while a run is active answers that run; <c>home.manage</c>.</summary>
    [HttpPost("demo-content")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType<DemoContentSeedStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DemoContentSeedStatusResponse>> SeedDemoContent(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await onboardingService.SeedDemoContentAsync(userId, cancellationToken));
    }

    /// <summary>The household's newest demo-content run, whoever started it, so every admin sees one state; "none"
    /// when none started in the last 24 hours.</summary>
    [HttpGet("demo-content/latest")]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType<DemoContentSeedStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DemoContentSeedStatusResponse>> GetLatestDemoContentRun(CancellationToken cancellationToken) =>
        Ok(await onboardingService.GetLatestDemoContentRunAsync(cancellationToken));
}
