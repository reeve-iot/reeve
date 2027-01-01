using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Api.Controllers;

/// <summary>Cross-repository marketplace surface, mounted alongside <see cref="PluginRepositoriesController"/>.
/// Browsing needs <c>integrations.read</c>, <c>integrations.view</c> or <c>integrations.manage</c>; installing needs <c>integrations.manage</c>, delegated there.</summary>
[ApiController]
[Route("api/plugins/marketplace")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginMarketplaceController(
    IPluginMarketplaceService marketplaceService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    /// <summary>Searches the catalogue. Marked <c>no-store</c> so paginated results never collide in shared
    /// caches.</summary>
    [HttpGet("search")]
    [ProducesResponseType<PluginMarketplaceSearchResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PluginMarketplaceSearchResponse>> Search(
        [FromQuery] string? q,
        [FromQuery(Name = "capability")] string[]? capability,
        [FromQuery] string? author,
        [FromQuery] PluginMarketplaceSort? sort,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var result = await marketplaceService.SearchAsync(
                userId,
                q,
                capability ?? Array.Empty<string>(),
                author,
                sort ?? PluginMarketplaceSort.Installs,
                page ?? 1,
                pageSize ?? 30,
                cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpGet("{repositoryId:guid}")]
    [ProducesResponseType<PluginMarketplaceDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginMarketplaceDetailDto>> Detail(Guid repositoryId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var detail = await marketplaceService.GetDetailAsync(userId, repositoryId, cancellationToken);
            if (detail == null) return NotFound();
            Response.Headers.CacheControl = "no-store";
            return Ok(detail);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }
}

/// <summary>Per-instance auto-update subscription. Mutation requires <c>integrations.manage</c>; reads
/// accept <c>integrations.read</c>, <c>integrations.view</c> or <c>integrations.manage</c>.</summary>
[ApiController]
[Route("api/plugins")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginAutoUpdateController(
    IPluginMarketplaceService marketplaceService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    [HttpGet("types/{pluginTypeId}/auto-update")]
    [ProducesResponseType<AutoUpdateSubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<AutoUpdateSubscriptionDto>> Get(string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var dto = await marketplaceService.GetAutoUpdateSubscriptionAsync(userId, pluginTypeId, cancellationToken);
            if (dto == null) return NoContent();
            return Ok(dto);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpPost("types/{pluginTypeId}/auto-update")]
    [ProducesResponseType<AutoUpdateSubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AutoUpdateSubscriptionDto>> Set(
        string pluginTypeId,
        [FromBody] SetAutoUpdateModeRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        if (request == null || string.IsNullOrWhiteSpace(request.Mode))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Mode is required."));

        try
        {
            var dto = await marketplaceService.SetAutoUpdateModeAsync(userId, pluginTypeId, request.Mode, cancellationToken);
            return Ok(dto);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Approves the parked auto-update version: runs the full install pipeline (sha256, signature,
    /// anomaly re-check) again before clearing the pending fields. The body names the version the caller reviewed;
    /// when another version is parked by then the approval is refused with 409 <c>pending_version_changed</c>.</summary>
    [HttpPost("types/{pluginTypeId}/auto-update/approve")]
    [ProducesResponseType<AutoUpdateSubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AutoUpdateSubscriptionDto>> Approve(
        string pluginTypeId,
        [FromBody] ResolveParkedAutoUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var dto = await marketplaceService.ApproveAutoUpdateAsync(userId, pluginTypeId, request.Version, cancellationToken: cancellationToken);
            return Ok(dto);
        }
        catch (PluginInstallFailedException ex)
        {
            var status = StatusForPendingApprovalFailure(ex);
            return StatusCode(status, CreatePendingApprovalProblem(status, ex));
        }
        catch (PluginInstallRequiresConfirmationException ex)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title  = "Plugin install requires confirmation",
                Detail = ex.Message,
            };
            problem.Extensions["reason"] = "requires_confirmation";
            problem.Extensions["anomalies"] = ex.Anomalies;
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Rejects the parked auto-update version, without installing: advances the baseline so the
    /// same version is not re-parked next sync. The body names the version the caller reviewed; when another
    /// version is parked by then the rejection is refused with 409 <c>pending_version_changed</c>.</summary>
    [HttpPost("types/{pluginTypeId}/auto-update/reject")]
    [ProducesResponseType<AutoUpdateSubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AutoUpdateSubscriptionDto>> Reject(
        string pluginTypeId,
        [FromBody] ResolveParkedAutoUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var dto = await marketplaceService.RejectAutoUpdateAsync(userId, pluginTypeId, request.Version, cancellationToken: cancellationToken);
            return Ok(dto);
        }
        catch (PluginInstallFailedException ex)
        {
            var status = StatusForPendingApprovalFailure(ex);
            return StatusCode(status, CreatePendingApprovalProblem(status, ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    private static int StatusForPendingApprovalFailure(PluginInstallFailedException ex) => ex.Reason switch
    {
        "subscription_not_found" => StatusCodes.Status404NotFound,
        "nothing_pending"        => StatusCodes.Status409Conflict,
        PluginInstallFailedException.PendingVersionChangedReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.InstallInProgressReason => StatusCodes.Status409Conflict,
        PluginOperationEndedException.OperationEndedReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.NoPluginPoolReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.InstallPoolRequiredReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.InstallPoolDiffersReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.ContainerSourceDiffersReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.PoolPythonUnfitReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.InstallPoolNotAnsweringReason => StatusCodes.Status503ServiceUnavailable,
        PluginInstallFailedException.InstallTimedOutReason => StatusCodes.Status503ServiceUnavailable,
        PluginInstallFailedException.PluginDirectoryNotWritableReason => StatusCodes.Status409Conflict,
        PluginInstallFailedException.InstanceDeletedReason => StatusCodes.Status409Conflict,
        PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason => StatusCodes.Status503ServiceUnavailable,
        _                        => StatusCodes.Status422UnprocessableEntity,
    };

    private static ProblemDetails CreatePendingApprovalProblem(int statusCode, PluginInstallFailedException ex)
    {
        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title  = "Auto-update approval failed",
            Detail = ex.Message,
        };
        problem.Extensions["errorCode"] = ex.Reason;
        problem.Extensions["reason"]    = ex.Reason;
        return problem;
    }
}
