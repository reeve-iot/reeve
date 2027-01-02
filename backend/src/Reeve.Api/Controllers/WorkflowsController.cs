using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Dependents;
using Reeve.PluginAbstractions.Automations;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Contracts;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using DraftAnalysisRequest = ReeveWorkflow.Editor.DraftAnalysisRequest;
using DraftAnalysisResponse = ReeveWorkflow.Editor.DraftAnalysisResponse;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/workflows")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowsController(
    WorkflowService workflowService,
    IWorkflowBundleService bundleService,
    AppAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    WorkflowBlockRegistry blockRegistry,
    WorkflowCompilationService compiler,
    Reeve.Infrastructure.Workflows.WorkflowActiveRuns activeRuns,
    Reeve.Infrastructure.Workflows.WorkflowRunCanceller canceller,
    WorkflowExpressionNames expressionNames) : ReeveControllerBase
{
    private const string WorkflowNotFoundMessage = "Workflow not found";

    private readonly WorkflowService workflowService = workflowService;
    private readonly IWorkflowBundleService bundleService = bundleService;
    private readonly AppAuthorizationService authorizationService = authorizationService;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly WorkflowBlockRegistry blockRegistry = blockRegistry;
    private readonly WorkflowCompilationService compiler = compiler;

    [HttpPost]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<CreateWorkflowResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CreateWorkflowResponse>> CreateWorkflow([FromBody] CreateWorkflowRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        var scriptingDenied = await CheckScriptingPermissionAsync(userId, request.DefinitionJson, workflowId: null, cancellationToken);
        if (scriptingDenied != null) return scriptingDenied;

        try
        {
            var created = await workflowService.CreateWorkflowAsync(userId, request, cancellationToken);
            return CreatedAtRoute(WorkflowApiRouteNames.GetWorkflow, new { id = created.Workflow.Id }, created);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    /// <summary>What the library's compile of a save makes of a posted draft, without Reeve's node validator; nothing is
    /// written. The editor shows it as the server's grading of every wire, projection and type it offers.</summary>
    [HttpPost("analysis")]
    [ProducesResponseType<DraftAnalysisResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DraftAnalysisResponse>> AnalyzeDraft([FromBody] DraftAnalysisRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var scriptingDenied = await CheckScriptingPermissionAsync(userId, request.DefinitionJson, request.WorkflowId, cancellationToken, audit: false);
        if (scriptingDenied != null) return scriptingDenied;

        try
        {
            var named = new WorkflowNamedDefinition(request.DefinitionJson, []);
            var analysis = await DraftAnalysisAnswer.AskAsync(async () =>
            {
                if (request.WorkflowId is { } workflowId)
                    await workflowService.EnsureOwnedAsync(userId, workflowId, cancellationToken);
                named = await expressionNames.ConvertAsync(userId, request.DefinitionJson, cancellationToken);
                return await compiler.AnalyzeAsync(
                    named.Json!, request.InputParametersJson, request.OutputParametersJson, cancellationToken);
            }, request.WorkflowId, cancellationToken);
            return Ok(new DraftAnalysisResponse(
                request.Revision, analysis.RegistryGeneration, named.Explain(analysis.Diagnostics), analysis.Nodes));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
    }

    [HttpGet("enabled")]
    [ProducesResponseType<WorkflowEnabledStatesResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<WorkflowEnabledStatesResponse>> GetWorkflowEnabledStates(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();
        return Ok(await workflowService.GetEnabledStatesAsync(userId, cancellationToken));
    }

    [HttpGet("script-holders")]
    [ProducesResponseType<WorkflowScriptHoldersResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<WorkflowScriptHoldersResponse>> GetWorkflowScriptHolders(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();
        return Ok(await workflowService.GetScriptHoldersAsync(userId, cancellationToken));
    }

    [HttpPut("{id:guid}/enabled")]
    [RefusesDeviceFilteredTokenSwitchingOn]
    [ProducesResponseType<WorkflowEnabledResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowEnabledResponse>> SetWorkflowEnabled(Guid id, [FromBody] SetEnabledRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();
        try
        {
            await workflowService.SetEnabledAsync(userId, id, request.IsEnabled, cancellationToken);
            return Ok(new WorkflowEnabledResponse(id, request.IsEnabled));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
    }

    [HttpPut("{id:guid}")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<UpdateWorkflowResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<UpdateWorkflowResponse>> UpdateWorkflow(Guid id, [FromBody] UpdateWorkflowRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var scriptingDenied = await CheckScriptingPermissionAsync(userId, request.DefinitionJson, workflowId: id, cancellationToken);
        if (scriptingDenied != null) return scriptingDenied;

        try
        {
            return Ok(await workflowService.UpdateWorkflowAsync(userId, id, request, cancellationToken));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpGet("{id:guid}/dependents")]
    [ProducesResponseType<IReadOnlyList<DependentResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<DependentResponse>>> GetWorkflowDependents(Guid id,
        [FromServices] IDependentsReader dependents, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            return Ok(await dependents.OfWorkflowAsync(userId, id, cancellationToken));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteWorkflow(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await workflowService.DeleteWorkflowAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
        catch (WorkflowInUseException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (WorkflowHasBlueprintInstallationException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (WorkflowHasActiveExecutionsException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }

    private const int ActiveRunsListed = 100;

    [HttpGet("{id:guid}/active-runs")]
    [ProducesResponseType<WorkflowActiveRunsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowActiveRunsResponse>> ListActiveRuns(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await workflowService.EnsureOwnedAsync(userId, id, cancellationToken);
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }

        var rows = await activeRuns.ListNewestAsync(id, ActiveRunsListed + 1, cancellationToken);
        return Ok(new WorkflowActiveRunsResponse(
            [.. rows.Take(ActiveRunsListed).Select(WorkflowExecutionsController.MapToSummary)],
            rows.Count > ActiveRunsListed));
    }

    [HttpPost("{id:guid}/active-runs/{executionId:guid}/cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelRun(Guid id, Guid executionId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await workflowService.EnsureOwnedAsync(userId, id, cancellationToken);
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }

        return WorkflowExecutionsController.CancelOutcome(await canceller.CancelAsync(executionId, id, cancellationToken));
    }

    [HttpGet("{id:guid}/export")]
    [ProducesResponseType<WorkflowExportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowExportDto>> ExportWorkflow(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var dto = await workflowService.ExportWorkflowAsync(userId, id, cancellationToken);
            return Ok(dto);
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
    }

    [HttpPost("import")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<CreateWorkflowResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CreateWorkflowResponse>> ImportWorkflow([FromBody] WorkflowImportRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var scriptingDenied = await CheckScriptingPermissionAsync(userId, request.Definition.DefinitionJson, workflowId: null, cancellationToken);
        if (scriptingDenied != null) return scriptingDenied;

        try
        {
            var imported = await workflowService.ImportWorkflowAsync(userId, request, cancellationToken);
            return CreatedAtRoute(WorkflowApiRouteNames.GetWorkflow, new { id = imported.Workflow.Id }, imported);
        }
        catch (WorkflowImportMissingBlockTypesException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (WorkflowImportMissingWorkflowsException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidWorkflowDefinitionException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPost("{id:guid}/versions/{versionNumber:int}/rollback")]
    [RefusesDeviceFilteredToken]
    [Authorize(Policy = "WorkflowsRollback")]
    [ProducesResponseType<WorkflowResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WorkflowResponse>> Rollback(Guid id, int versionNumber, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var workflow = await workflowService.RollbackWorkflowAsync(userId, id, versionNumber, cancellationToken);
            return Ok(workflow);
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
        catch (WorkflowVersionNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workflow version not found"));
        }
        catch (CannotRollbackToActiveVersionException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPost("{id:guid}/publish")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<WorkflowResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WorkflowResponse>> PublishDraft(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var existing = await workflowService.GetWorkflowAsync(userId, id, cancellationToken);
            var scriptingDenied = await CheckScriptingPermissionAsync(userId, existing.DefinitionJson, workflowId: id, cancellationToken);
            if (scriptingDenied != null) return scriptingDenied;
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }

        try
        {
            var workflow = await workflowService.PublishWorkflowAsync(userId, id, cancellationToken);
            return Ok(workflow);
        }
        catch (NoDraftVersionToPublishException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, WorkflowNotFoundMessage));
        }
    }

    [HttpGet("bundle/export")]
    [ProducesResponseType<FileContentResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ExportBundle([FromQuery] string? ids, [FromQuery] string? sceneIds, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var workflowIds = ParseGuids(ids);
            var sceneIdList = ParseGuids(sceneIds);

            if (workflowIds.Count == 0)
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "At least one workflow ID must be specified"));

            var zipData = await bundleService.ExportBundleAsync(userId, workflowIds, sceneIdList, cancellationToken);
            return File(zipData, "application/zip", $"workflows-bundle-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
        }
        catch (InvalidOperationException exception) when (exception is not WorkflowDoesNotCompileException
            && !DatabaseContention.IsDatabaseFault(exception))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPost("bundle/validate")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType<BundleImportValidationResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BundleImportValidationResult>> ValidateBundle(IFormFile file, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out _))
            return Unauthorized();

        if (file == null || file.Length == 0)
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "No file provided"));

        try
        {
            using var memoryStream = new MemoryStream();
            await file.CopyToAsync(memoryStream, cancellationToken);
            var result = await bundleService.ValidateBundleAsync(memoryStream.ToArray(), cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException exception) when (exception is not WorkflowDoesNotCompileException
            && !DatabaseContention.IsDatabaseFault(exception))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidDataException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "The uploaded file is not a valid workflow bundle archive."));
        }
    }

    [HttpPost("bundle/import")]
    [RefusesDeviceFilteredToken]
    [Consumes("multipart/form-data")]
    [ProducesResponseType<BundleBulkImportResult>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<BundleBulkImportResult>> ImportBundle(IFormFile file, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        if (file == null || file.Length == 0)
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "No file provided"));

        try
        {
            using var memoryStream = new MemoryStream();
            await file.CopyToAsync(memoryStream, cancellationToken);

            var bundleData = memoryStream.ToArray();
            var formRequest = DeserializeFormRequest(Request.Form);
            var bundleImportRequest = await WorkflowBundleService.ConvertFormRequestToBundleImportAsync(bundleData, formRequest, cancellationToken);

            foreach (var (_, wfDto) in bundleImportRequest.Workflows)
            {
                var scriptingDenied = await CheckScriptingPermissionAsync(userId, wfDto.DefinitionJson, workflowId: null, cancellationToken);
                if (scriptingDenied != null) return scriptingDenied;
            }

            var result = await bundleService.ImportBundleAsync(userId, bundleData, bundleImportRequest, cancellationToken);
            return CreatedAtRoute(WorkflowApiRouteNames.GetWorkflows, result);
        }
        catch (InvalidOperationException exception) when (exception is not WorkflowDoesNotCompileException
            && !DatabaseContention.IsDatabaseFault(exception))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (InvalidDataException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "The uploaded file is not a valid workflow bundle archive."));
        }
    }

    private async Task<ObjectResult?> CheckScriptingPermissionAsync(
        Guid userId,
        string? definitionJson,
        Guid? workflowId,
        CancellationToken cancellationToken,
        bool audit = true)
    {
        if (!blockRegistry.ContainsPrivilegedBlock(definitionJson))
            return null;

        var permissions = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        if (permissions.Contains(PermissionCodes.WorkflowsScripting, StringComparer.OrdinalIgnoreCase))
            return null;

        try
        {
            if (audit) await auditWriter.WriteAsync(new AuditEntry(
                ActorUserId: userId,
                Action: "workflow.scripting.denied",
                EntityType: "Workflow",
                EntityId: workflowId,
                Metadata: new { Reason = "author-time" }), cancellationToken);
        }
        catch
        {
        }

        return StatusCode(StatusCodes.Status403Forbidden,
            CreateProblem(StatusCodes.Status403Forbidden,
                "This workflow contains scripting blocks that require the 'workflows.scripting' permission. " +
                "Contact an administrator to have this permission granted to your account."));
    }

    private static List<Guid> ParseGuids(string? ids)
    {
        if (string.IsNullOrWhiteSpace(ids))
            return [];

        return ids.Split(',')
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => Guid.TryParse(s, out var guid) ? guid : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToList();
    }

    private static BundleImportFormRequest DeserializeFormRequest(IFormCollection form)
    {
        var options = JsonSerializerOptionsDefaults.CanonicalWire;

        IReadOnlyDictionary<string, string>? ParseDictionary(string fieldName)
        {
            if (!form.TryGetValue(fieldName, out var value) || string.IsNullOrEmpty(value.ToString()))
                return null;
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(value.ToString(), options);
        }

        Guid? ParseFolderId(string fieldName)
        {
            if (!form.TryGetValue(fieldName, out var value) || string.IsNullOrEmpty(value.ToString()))
                return null;
            return value.ToString() is { Length: 36 } text && Guid.TryParseExact(text, "D", out var guid)
                ? guid
                : throw new WorkflowSaveRefusedException($"The form field '{fieldName}' is not a folder id.", WorkflowFolderRefusalCodes.FolderMalformed);
        }

        return new BundleImportFormRequest(
            DeviceIdMapping: ParseDictionary("deviceIdMapping"),
            RoomIdMapping: ParseDictionary("roomIdMapping"),
            WorkflowNameOverrides: ParseDictionary("workflowNameOverrides"),
            SceneNameOverrides: ParseDictionary("sceneNameOverrides"),
            FolderId: ParseFolderId("folderId"));
    }
}
