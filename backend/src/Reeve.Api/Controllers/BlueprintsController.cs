using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/blueprints")]
public sealed class BlueprintsController(IBlueprintRepositoryService blueprintService) : ReeveControllerBase
{
    private static readonly Guid HomeId = SeedIds.HomeId;

    [HttpGet]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<BlueprintSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<BlueprintSummaryDto>>> ListBlueprints(
        [FromQuery] string? tag,
        [FromQuery] Guid? repoId,
        [FromQuery] string? trust,
        [FromQuery] string? search,
        CancellationToken cancellationToken)
    {
        TryGetCurrentUserId(out var userId);
        var blueprints = await blueprintService.ListBlueprintsAsync(tag, repoId, trust, search, userId == Guid.Empty ? null : userId, cancellationToken);
        return Ok(blueprints);
    }

    [HttpGet("updates")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<UpdateAvailableDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<UpdateAvailableDto>>> CheckForUpdates(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var updates = await blueprintService.CheckForUpdatesAsync(userId, cancellationToken);
        return Ok(updates);
    }

    [HttpGet("{repoId:guid}/{blueprintId}")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BlueprintDetailsDto>> GetBlueprintDetails(Guid repoId, string blueprintId, CancellationToken cancellationToken)
    {
        TryGetCurrentUserId(out var userId);

        try
        {
            var details = await blueprintService.GetBlueprintDetailsAsync(repoId, blueprintId, userId == Guid.Empty ? null : userId, cancellationToken);
            return Ok(details);
        }
        catch (BlueprintRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Blueprint not found"));
        }
    }

    /// <summary>Install with typed input bindings.</summary>
    [HttpPost("{repoId:guid}/{blueprintId}/install-with-inputs")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<InstallBlueprintResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<InstallBlueprintResponse>> InstallBlueprintWithInputs(
        Guid repoId,
        string blueprintId,
        [FromBody] InstallBlueprintWithInputsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var result = await blueprintService.InstallBlueprintAsync(
                userId, HomeId, repoId, blueprintId, request, request.ApproveScripts, cancellationToken);
            return Ok(result);
        }
        catch (BlueprintRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Blueprint not found"));
        }
        catch (BlueprintTamperedOrUnavailableException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (WorkflowScriptingPermissionException ex)
        {
            return ForbiddenFromPermission(ex);
        }
        catch (BlueprintCSharpScriptApprovalRequiredException ex)
        {
            return ScriptApprovalRequired(ex);
        }
        catch (InvalidBlueprintManifestException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (BlueprintInputBindingValidationException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("installations/{installationId:guid}")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UninstallBlueprint(Guid installationId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await blueprintService.UninstallBlueprintAsync(userId, installationId, cancellationToken);
            return NoContent();
        }
        catch (BlueprintInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Blueprint installation not found"));
        }
    }
}
