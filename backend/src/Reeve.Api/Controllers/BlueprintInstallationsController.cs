using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Reeve.Application.Blueprints;
using ReeveWorkflow.Core.Execution;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.Controllers;

/// <summary>Blueprint installation management. Every endpoint requires
/// <see cref="PermissionCodes.BlueprintsInstall"/>.</summary>
[ApiController]
[Route("api/blueprint-installations")]
public sealed class BlueprintInstallationsController(IBlueprintRepositoryService blueprintService) : ReeveControllerBase
{
    private const string InstallationNotFoundMessage = "Installation not found";

    private static readonly Guid HomeId = SeedIds.HomeId;

    [HttpGet("{installationId:guid}")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintInstallationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BlueprintInstallationDto>> GetInstallation(
        Guid installationId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var installation = await blueprintService.GetInstallationAsync(userId, installationId, cancellationToken);
            return Ok(installation);
        }
        catch (BlueprintInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, InstallationNotFoundMessage));
        }
    }

    [HttpGet]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<BlueprintInstallationDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<BlueprintInstallationDto>>> GetInstallations(
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var installations = await blueprintService.GetInstallationsAsync(userId, cancellationToken);
        return Ok(installations);
    }

    [HttpPost("{installationId:guid}/update")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<UpdateBlueprintResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UpdateBlueprintResult>> UpdateInstallation(
        Guid installationId, [FromQuery] bool approveScripts = false, [FromQuery] bool discardDraft = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var result = await blueprintService.UpdateInstallationAsync(
                userId, HomeId, installationId, approveScripts, discardDraft, cancellationToken);

            if (result.RequiresNewBindings)
            {
                return Conflict(CreateProblem(StatusCodes.Status409Conflict,
                    $"Update requires new input bindings for: {string.Join(", ", result.MissingInputNames)}"));
            }

            return Ok(result);
        }
        catch (BlueprintInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, InstallationNotFoundMessage));
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Blueprint not found"));
        }
        catch (BlueprintInputBindingValidationException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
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
        catch (BlueprintWorkflowDraftWouldBeDiscardedException ex)
        {
            return Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict, BlueprintWorkflowDraftWouldBeDiscardedException.ErrorCode, ex.Message));
        }
    }

    [HttpGet("{installationId:guid}/binding-errors")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<BindingErrorDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyCollection<BindingErrorDto>>> GetBindingErrors(
        Guid installationId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var errors = await blueprintService.GetBindingErrorsAsync(userId, HomeId, installationId, cancellationToken);
            var dtos = errors.Select(e => new BindingErrorDto(e.InputName, e.ErrorCode, e.Detail)).ToArray();
            return Ok(dtos);
        }
        catch (BlueprintInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, InstallationNotFoundMessage));
        }
    }

    [HttpPost("{installationId:guid}/repair")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintInstallationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BlueprintInstallationDto>> RepairInstallation(
        Guid installationId,
        [FromBody] RepairInstallationRequest request,
        [FromQuery] bool approveScripts = false,
        [FromQuery] bool discardDraft = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var installation = await blueprintService.RepairInstallationAsync(
                userId, HomeId, installationId, request, approveScripts, discardDraft, cancellationToken);
            return Ok(installation);
        }
        catch (BlueprintInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, InstallationNotFoundMessage));
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Blueprint not found"));
        }
        catch (BlueprintInputBindingValidationException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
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
        catch (BlueprintWorkflowDraftWouldBeDiscardedException ex)
        {
            return Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict, BlueprintWorkflowDraftWouldBeDiscardedException.ErrorCode, ex.Message));
        }
    }

    /// <summary>Manually revalidates all active installations. Rate-limited to 1 request/minute/home.</summary>
    [HttpPost("validate-all")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [EnableRateLimiting("blueprints-validate-all")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ValidateAll(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        await blueprintService.ValidateAllInstallationsAsync(userId, HomeId, cancellationToken);
        return Accepted();
    }
}
