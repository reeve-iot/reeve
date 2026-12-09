using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Globalization;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/users/me/onboarding")]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName)]
[SessionCookieOnly]
public sealed class OnboardingController(
    IOnboardingService onboardingService,
    IAuthorizationService authorizationService) : ReeveControllerBase
{
    private const string InteractiveAuthenticationRequiredMessage = "interactive authentication required";

    [HttpGet]
    [ProducesResponseType<OnboardingStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<OnboardingStatusResponse>> GetStatus(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InteractiveAuthenticationRequiredMessage));
        }

        var acceptLanguage = Request.Headers.AcceptLanguage.FirstOrDefault();
        var acceptTimezone = Request.Headers.TryGetValue("Accept-Timezone", out var tz) ? tz.FirstOrDefault() : null;

        var status = await onboardingService.GetStatusAsync(userId, acceptLanguage, acceptTimezone, cancellationToken);
        if (status.ShouldShow && !await HoldsAsync(PermissionCodes.HomeManage))
        {
            status = status with { ShouldShow = false };
        }

        return Ok(status);
    }

    [HttpPost("complete")]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType<CompleteOnboardingResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CompleteOnboardingResponse>> Complete(
        [FromBody] CompleteOnboardingRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InteractiveAuthenticationRequiredMessage));
        }

        if (string.IsNullOrWhiteSpace(request.Timezone))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Timezone is required."));
        }

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(request.Timezone);
        }
        catch (TimeZoneNotFoundException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Timezone '{request.Timezone}' is not a recognized IANA or Windows timezone identifier."));
        }

        if (string.IsNullOrWhiteSpace(request.Locale))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Locale is required."));
        }

        try
        {
            CultureInfo.GetCultureInfo(request.Locale, predefinedOnly: true);
        }
        catch (CultureNotFoundException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Locale '{request.Locale}' is not a recognized BCP-47 language tag."));
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Currency is required."));
        }

        if (!CurrencyCodes.IsValid(request.Currency))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Currency '{request.Currency}' must be a 3-letter uppercase ISO 4217 currency code."));
        }

        if (!string.IsNullOrWhiteSpace(request.FirstRoomName) && !await HoldsAsync(PermissionCodes.RoomsManage))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                CreateProblem(StatusCodes.Status403Forbidden, "Adding the first room needs the permission to manage rooms."));
        }

        try
        {
            return Ok(await onboardingService.CompleteAsync(userId, request, cancellationToken));
        }
        catch (OnboardingAlreadyCompletedException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }

    private async Task<bool> HoldsAsync(string permissionCode) =>
        (await authorizationService.AuthorizeAsync(User, resource: null, permissionCode)).Succeeded;

    /// <summary>Whether demo content could be deployed now, asked by the wizard before it offers it. It reads the workload
    /// settings and may sync the plugin index, so it takes the permission the Home settings demo action takes.</summary>
    [HttpGet("demo-preflight")]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType<DemoContentPreflightResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DemoContentPreflightResponse>> GetDemoPreflight(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out _))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InteractiveAuthenticationRequiredMessage));
        }

        try
        {
            return Ok(await onboardingService.GetDemoContentPreflightAsync(cancellationToken));
        }
        catch (TimeoutException ex)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, CreateProblem(StatusCodes.Status504GatewayTimeout, ex.Message));
        }
    }

    [HttpPost("skip")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> Skip(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InteractiveAuthenticationRequiredMessage));
        }

        if (!await HoldsAsync(PermissionCodes.HomeManage))
        {
            return Forbid();
        }

        await onboardingService.SkipAsync(userId, cancellationToken);
        return Ok();
    }
}
