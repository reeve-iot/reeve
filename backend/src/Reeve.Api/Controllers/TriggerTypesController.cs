using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.PluginAbstractions.Automations;
using Reeve.Application.Automations;
using Reeve.Contracts;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/trigger-types")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class TriggerTypesController(IWorkflowService workflowService) : ReeveControllerBase
{
    private readonly IWorkflowService workflowService = workflowService;

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<TriggerTypeResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<TriggerTypeResponse>>> GetTriggerTypes(CancellationToken cancellationToken)
    {
        var triggerTypes = await workflowService.GetTriggerTypesAsync(cancellationToken);
        return Ok(triggerTypes);
    }
}
