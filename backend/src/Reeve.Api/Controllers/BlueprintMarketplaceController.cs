using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using ReeveWorkflow.Core.Execution;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Api.Controllers;

/// <summary>Blueprint marketplace endpoints. All read endpoints require <c>blueprints.install</c> — there is
/// no separate "view" permission for blueprints.</summary>
[ApiController]
[Route("api/blueprints/marketplace")]
public sealed class BlueprintMarketplaceController(
    IBlueprintMarketplaceService marketplaceService,
    IBlueprintRepositoryService blueprintService,
    IAuditWriter auditWriter) : ReeveControllerBase
{
    private static readonly Guid HomeId = SeedIds.HomeId;

    /// <summary>GET /api/blueprints/marketplace Returns a paginated, filterable list of marketplace blueprint cards.</summary>
    [HttpGet]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintMarketplaceListDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<BlueprintMarketplaceListDto>> ListMarketplace(
        [FromQuery] string? category,
        [FromQuery] Guid? repoId,
        [FromQuery] string? search,
        [FromQuery] bool? hasRecentUpdates,
        [FromQuery] int page = 1,
        [FromQuery] int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var request = new BlueprintMarketplaceListRequest(
            category, repoId, search, hasRecentUpdates, page, pageSize);

        var result = await marketplaceService.ListAsync(request, cancellationToken);

        return Ok(result);
    }

    /// <summary>Returns the detail view for one blueprint, including manifest and inputs schema.</summary>
    [HttpGet("{repoId:guid}/{slug}")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintMarketplaceDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BlueprintMarketplaceDetailDto>> GetDetail(
        Guid repoId,
        string slug,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await marketplaceService.GetDetailAsync(repoId, slug, cancellationToken);
            return Ok(detail);
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Blueprint '{slug}' not found in repository {repoId}"));
        }
    }

    /// <summary>Lists the cached blueprint version and the caller's installed versions, for rollback support.</summary>
    [HttpGet("{repoId:guid}/{slug}/versions")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<BlueprintVersionDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<BlueprintVersionDto>>> GetVersions(
        Guid repoId,
        string slug,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var versions = await marketplaceService.GetInstalledVersionsAsync(userId, repoId, slug, cancellationToken);
        return Ok(versions);
    }

    /// <summary>Installs a blueprint: creates its workflow and records a BlueprintInstall row for rollback.</summary>
    [HttpPost("{repoId:guid}/{slug}/install")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<InstallBlueprintResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<InstallBlueprintResponse>> InstallBlueprint(
        Guid repoId,
        string slug,
        [FromBody] InstallBlueprintWithInputsRequest request,
        [FromQuery] bool approveScripts = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var response = await blueprintService.InstallBlueprintAsync(
                userId, HomeId, repoId, slug, request, approveScripts, cancellationToken);

            var contentSnapshot = await GetContentSnapshotAsync(repoId, slug, cancellationToken);
            var bindingsJson = request.InputBindings != null
                ? System.Text.Json.JsonSerializer.Serialize(request.InputBindings)
                : "{}";

            await marketplaceService.RecordInstallAsync(
                repositoryId: repoId,
                blueprintSlug: slug,
                version: request.Version,
                contentSnapshotJson: contentSnapshot,
                inputBindingsJson: bindingsJson,
                installedByUserId: userId,
                cancellationToken: cancellationToken);

            await auditWriter.WriteAsync(
                new AuditEntry(userId, "blueprint.installed", "Blueprint", null,
                    new { repositoryId = repoId, blueprintSlug = slug, version = request.Version }),
                cancellationToken);

            return Ok(response);
        }
        catch (BlueprintNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, $"Blueprint '{slug}' not found"));
        }
        catch (BlueprintInputBindingValidationException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (BlueprintTamperedOrUnavailableException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Blueprint is tampered or unavailable"));
        }
    }

    /// <summary>Rewrites the workflow of one installation from the stored copy of a prior version, keeping the input
    /// values of the installation.</summary>
    [HttpPost("{repoId:guid}/{slug}/rollback")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintRollbackResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BlueprintRollbackResponse>> RollbackBlueprint(
        Guid repoId,
        string slug,
        [FromBody] BlueprintRollbackRequest request,
        [FromQuery] bool approveScripts = false,
        [FromQuery] bool discardDraft = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var response = await blueprintService.RollbackInstallationAsync(
                userId, HomeId, repoId, slug, request, approveScripts, discardDraft, cancellationToken);
            return Ok(response);
        }
        catch (BlueprintRollbackInputsRequiredException ex)
        {
            var problem = CreateProblemWithCode(
                StatusCodes.Status409Conflict, BlueprintRollbackInputsRequiredException.ErrorCode, ex.Message);
            problem.Extensions["inputsSchemaJson"] = ex.InputsSchemaJson;
            return Conflict(problem);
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

    /// <summary>Uninstalls a blueprint: clears the provenance that otherwise makes its generated workflow
    /// undeletable. With <c>deleteWorkflow=true</c>, normal delete guards still apply and can abort the whole op.</summary>
    [HttpDelete("/api/blueprints/installed/{repoId:guid}/{slug}")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<BlueprintUninstallResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BlueprintUninstallResponse>> UninstallBlueprint(
        Guid repoId, string slug, [FromQuery] bool deleteWorkflow = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var result = await marketplaceService.UninstallAsync(userId, repoId, slug, deleteWorkflow, cancellationToken);
        return Ok(result);
    }

    /// <summary>GET /api/blueprints/installed Lists the caller's installed blueprints, one per repository and blueprint, enriched
    /// with the caller's most recent install history row where there is one.</summary>
    [HttpGet("/api/blueprints/installed")]
    [Authorize(Policy = PermissionCodes.BlueprintsInstall)]
    [ProducesResponseType<IReadOnlyCollection<InstalledBlueprintDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<InstalledBlueprintDto>>> GetInstalledBlueprints(
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var result = await marketplaceService.GetInstalledBlueprintsAsync(userId, cancellationToken);
        return Ok(result);
    }

    private async Task<string> GetContentSnapshotAsync(Guid repoId, string slug, CancellationToken cancellationToken)
    {
        var detail = await marketplaceService.GetDetailAsync(repoId, slug, cancellationToken);
        if (detail.ContentJson is not { Length: > 0 } content || string.IsNullOrWhiteSpace(content) || content == "{}")
            throw new BlueprintTamperedOrUnavailableException(slug);
        return content;
    }
}
