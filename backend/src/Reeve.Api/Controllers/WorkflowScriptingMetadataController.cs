using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Automations;

using ReeveWorkflow.Abstractions;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;
namespace Reeve.Api.Controllers;

/// <summary>Exposes the C# Script "cheatsheet" — globals, imports, assemblies, and the <c>Host</c> facade's
/// member surface. Read-only; gated by the same <c>automations.manage</c> permission as authoring.</summary>
[ApiController]
[Route("api/workflow-scripting-metadata")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowScriptingMetadataController(IWorkflowService workflowService) : ReeveControllerBase
{
    private readonly IWorkflowService workflowService = workflowService;

    [HttpGet]
    [ProducesResponseType<WorkflowScriptingMetadataResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<WorkflowScriptingMetadataResponse>> GetScriptingMetadata(CancellationToken cancellationToken)
    {
        var metadata = await workflowService.GetScriptingMetadataAsync(cancellationToken);
        return Ok(metadata);
    }
}
