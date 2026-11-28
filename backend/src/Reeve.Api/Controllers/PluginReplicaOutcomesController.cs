using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Workloads.ModuleSwap;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/plugins/types/{pluginTypeId}/replica-outcomes")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class PluginReplicaOutcomesController(PluginReplicaOutcomes outcomes) : ReeveControllerBase
{
    /// <summary>What each counted replica did with the type's workflow blocks at its last update and at an
    /// uninstall, read from this replica's records and its peers' runtime reports.</summary>
    [HttpGet]
    [ProducesResponseType<PluginReplicaOutcomesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PluginReplicaOutcomesResponse>> Get(string pluginTypeId, CancellationToken cancellationToken) =>
        Ok(await outcomes.ReadOutcomesAsync(pluginTypeId.Trim(), cancellationToken));
}
