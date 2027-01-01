using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Api.Controllers;

/// <summary>GitHub-backed plugin distribution, mounted under <c>/api/plugins</c> to stay coherent
/// with <see cref="PluginsController"/>. Lists accept <c>integrations.view</c> or <c>integrations.manage</c>; everything else requires
/// <c>integrations.manage</c>.</summary>
[ApiController]
[Route("api/plugins/repositories")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PluginRepositoriesController(
    IPluginRepositoryService pluginRepositoryService,
    IHostApplicationLifetime hostLifetime) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private static readonly TimeSpan ManualSyncTimeout = TimeSpan.FromMinutes(10);

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<PluginRepositoryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<PluginRepositoryDto>>> List(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            return Ok(await pluginRepositoryService.ListRepositoriesAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpPost]
    [ProducesResponseType<PluginRepositoryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PluginRepositoryDto>> Add([FromBody] AddPluginRepositoryRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var result = await pluginRepositoryService.AddRepositoryAsync(userId, request, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(List), new { }, result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            await pluginRepositoryService.DeleteRepositoryAsync(userId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Manual sync trigger, rate limited to 10/hour/user. Deliberately takes no
    /// <see cref="CancellationToken"/>: tying it to <c>HttpContext.RequestAborted</c> let a closed tab silently truncate the walk; bounded by <see cref="ManualSyncTimeout"/> and shutdown instead.</summary>
    [HttpPost("{id:guid}/sync")]
    [EnableRateLimiting("plugin-sync")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Sync(Guid id)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        using var sync = CancellationTokenSource.CreateLinkedTokenSource(hostLifetime.ApplicationStopping);
        sync.CancelAfter(ManualSyncTimeout);

        try
        {
            await pluginRepositoryService.SyncRepositoryAsync(userId, id, cancellationToken: sync.Token);
            return NoContent();
        }
        catch (PluginInstallFailedException ex)
        {
            var status = ex.Reason == "repository_not_found" ? StatusCodes.Status404NotFound : StatusCodes.Status422UnprocessableEntity;
            return StatusCode(status, CreateInstallProblem(status, ex));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return Accepted();
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpGet("{id:guid}/releases")]
    [ProducesResponseType<IReadOnlyCollection<PluginRepositoryReleaseDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyCollection<PluginRepositoryReleaseDto>>> Releases(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            return Ok(await pluginRepositoryService.ListReleasesAsync(userId, id, cancellationToken));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    [HttpPost("{id:guid}/install")]
    [ProducesResponseType<InstallPluginFromRepositoryResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<InstallPluginFromRepositoryResponse>> Install(
        Guid id,
        [FromBody] InstallPluginFromRepositoryRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var result = await pluginRepositoryService.InstallAsync(userId, id, request, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(List), new { }, result);
        }
        catch (PluginInstallRequiresConfirmationException ex)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Plugin install requires confirmation",
                Detail = ex.Message,
            };
            problem.Extensions["reason"] = "requires_confirmation";
            problem.Extensions["anomalies"] = ex.Anomalies
                .Select(a => new PluginUpdateAnomalyDto(a.Code, a.Severity, a.Previous, a.Candidate))
                .ToList();
            return StatusCode(StatusCodes.Status409Conflict, problem);
        }
        catch (Reeve.Application.Plugins.PluginConfigFieldInvalidException ex)
        {
            return BadRequest(PluginsController.CreateInvalidFieldsProblem(ex));
        }
        catch (PluginRequiredPermissionsMissingException ex)
        {
            var problem = CreateInstallProblem(StatusCodes.Status422UnprocessableEntity, ex);
            problem.Extensions["missingRequiredCodes"] = ex.MissingCodes;
            return StatusCode(StatusCodes.Status422UnprocessableEntity, problem);
        }
        catch (PluginInstallFailedException ex)
        {
            var status = ex.Reason switch
            {
                "release_not_found" or "repository_not_found" => StatusCodes.Status404NotFound,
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
                PluginInstallFailedException.InstanceNotNamedReason => StatusCodes.Status400BadRequest,
                PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status422UnprocessableEntity,
            };
            return StatusCode(status, CreateInstallProblem(status, ex));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    /// <summary>Sets or clears the ML-DSA-65 signing key for a plugin repository; subsequent installs are
    /// verified against it. Passing null clears the key, disabling verification for this repo.</summary>
    [HttpPut("{id:guid}/signing-key")]
    [ProducesResponseType<PluginRepositoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginRepositoryDto>> SetSigningKey(
        Guid id,
        [FromBody] SetPluginRepositorySigningKeyRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));

        try
        {
            var result = await pluginRepositoryService.SetSigningKeyAsync(userId, id, request, cancellationToken: cancellationToken);
            return Ok(result);
        }
        catch (PluginInstallFailedException ex) when (ex.Reason == "repository_not_found")
        {
            return StatusCode(StatusCodes.Status404NotFound, CreateInstallProblem(StatusCodes.Status404NotFound, ex));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
        }
    }

    private static ProblemDetails CreateInstallProblem(int statusCode, PluginInstallFailedException ex)
    {
        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = "Plugin install failed",
            Detail = ex.Message,
        };
        problem.Extensions["errorCode"] = ex.Reason;
        problem.Extensions["reason"] = ex.Reason;
        return problem;
    }
}
