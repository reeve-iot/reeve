using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Mobile device-onboarding HTTP API — a thin seam over <see cref="IDeviceOnboardingService"/>.
/// It holds no logger, so the complete-request body and commissioning passcode are never logged.</summary>
[ApiController]
[Route("api/onboarding")]
[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName)]
[SessionCookieOnly]
[NoResponseCompression]
public class DeviceOnboardingController(
    IDeviceOnboardingService onboardingService,
    IAuthorizationService authorizationService,
    ReeveDbContext dbContext) : ReeveControllerBase
{
    /// <summary>The onboarding offers available to the authorized caller.</summary>
    [HttpGet("offers")]
    [ProducesResponseType<IReadOnlyList<DeviceOnboardingOfferDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<DeviceOnboardingOfferDto>>> GetOffers(CancellationToken cancellationToken)
    {
        if (!TryAuthorize(out var forbidden, out var userId))
        {
            return forbidden!;
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.DevicesOnboard, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        var caller = await BuildCallerAsync(userId, cancellationToken);
        var offers = await onboardingService.GetOffersAsync(caller, cancellationToken);
        return Ok(offers);
    }

    /// <summary>Create a pending onboarding session against the {kind, pluginInstanceId} target.</summary>
    [HttpPost("initiate")]
    [ProducesResponseType<DeviceOnboardingSessionDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceOnboardingSessionDto>> Initiate(
        [FromBody] InitiateDeviceOnboardingRequest request, CancellationToken cancellationToken)
    {
        if (!TryAuthorize(out var forbidden, out var userId))
        {
            return forbidden!;
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.DevicesOnboard, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        var caller = await BuildCallerAsync(userId, cancellationToken);
        var result = await onboardingService.InitiateAsync(caller, request, cancellationToken);

        return result.Status switch
        {
            InitiateOnboardingStatus.Created =>
                StatusCode(StatusCodes.Status201Created, result.Session),
            InitiateOnboardingStatus.Forbidden =>
                StatusCode(StatusCodes.Status403Forbidden,
                    CreateProblem(StatusCodes.Status403Forbidden, "You do not have access to the requested onboarding target.")),
            InitiateOnboardingStatus.TargetUnavailable =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, "The requested onboarding target is not available.")),
            InitiateOnboardingStatus.KindMismatch =>
                BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "The requested onboarding kind does not match the target provider.")),
            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected onboarding result.")),
        };
    }

    /// <summary>The session status, returned ONLY to its owning principal; a foreign or unknown id is a 404.</summary>
    [HttpGet("session/{id}")]
    [ProducesResponseType<DeviceOnboardingSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceOnboardingSessionDto>> GetSession(string id, CancellationToken cancellationToken)
    {
        if (!TryAuthorize(out var forbidden, out var userId))
        {
            return forbidden!;
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.DevicesOnboard, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        var caller = await BuildCallerAsync(userId, cancellationToken);
        var session = await onboardingService.GetSessionAsync(id, caller, cancellationToken);

        return session is null
            ? NotFound(CreateProblem(StatusCodes.Status404NotFound, "Onboarding session not found."))
            : Ok(session);
    }

    /// <summary>Complete the identified session, mapping the service's terminal-state result.</summary>
    [HttpPost("complete")]
    [ProducesResponseType<DeviceOnboardingSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceOnboardingSessionDto>> Complete(
        [FromBody] CompleteDeviceOnboardingRequest request, CancellationToken cancellationToken)
    {
        if (!TryAuthorize(out var forbidden, out var userId))
        {
            return forbidden!;
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.DevicesOnboard, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        var caller = await BuildCallerAsync(userId, cancellationToken);
        var result = await onboardingService.CompleteAsync(caller, request, cancellationToken);

        return result.Access switch
        {
            CompleteOnboardingAccess.Ok => Ok(result.Session),
            CompleteOnboardingAccess.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, "Onboarding session not found.")),
            CompleteOnboardingAccess.Forbidden =>
                StatusCode(StatusCodes.Status403Forbidden,
                    CreateProblem(StatusCodes.Status403Forbidden, "You do not have access to the requested onboarding target.")),
            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected onboarding result.")),
        };
    }

    /// <summary>Cancel a still-<c>Pending</c> session. Anything further along is refused with 409, which the
    /// mobile Matter handler treats as unrecoverable so the client drops its dead hold.</summary>
    [HttpPost("session/{sessionId}/cancel")]
    [ProducesResponseType<DeviceOnboardingSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<DeviceOnboardingSessionDto>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeviceOnboardingSessionDto>> Cancel(string sessionId, CancellationToken cancellationToken)
    {
        if (!TryAuthorize(out var forbidden, out var userId))
        {
            return forbidden!;
        }

        try
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.DevicesOnboard, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }

        var caller = await BuildCallerAsync(userId, cancellationToken);
        var result = await onboardingService.CancelAsync(sessionId, caller, cancellationToken);

        return result.Access switch
        {
            CancelOnboardingAccess.Cancelled => Ok(result.Session),
            CancelOnboardingAccess.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, "Onboarding session not found.")),
            CancelOnboardingAccess.Forbidden =>
                StatusCode(StatusCodes.Status403Forbidden,
                    CreateProblem(StatusCodes.Status403Forbidden, "You do not have access to the requested onboarding target.")),
            CancelOnboardingAccess.NotCancellable =>
                StatusCode(StatusCodes.Status409Conflict, result.Session),
            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected onboarding result.")),
        };
    }

    private bool TryAuthorize(out ObjectResult? unauthorized, out Guid userId)
    {
        if (!TryGetCurrentUserId(out userId))
        {
            unauthorized = Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "interactive authentication required"));
            return false;
        }

        unauthorized = null;
        return true;
    }

    private async Task<OnboardingCaller> BuildCallerAsync(Guid userId, CancellationToken cancellationToken)
        => new(userId, await ResolveAuthorizedInstanceIdsAsync(cancellationToken));

    /// <summary>With no per-instance ACL this is every enabled plugin instance; the service narrows it to the
    /// live, offerable providers. Virtual so controller unit tests can override it.</summary>
    protected virtual async Task<IReadOnlySet<Guid>> ResolveAuthorizedInstanceIdsAsync(CancellationToken cancellationToken)
    {
        var ids = await dbContext.PluginInstances
            .AsNoTracking()
            .Where(p => p.IsEnabled)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }
}
