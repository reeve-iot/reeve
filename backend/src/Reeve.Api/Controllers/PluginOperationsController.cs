using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/plugins/operations")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
public sealed class PluginOperationsController(IPluginOperations operations) : ReeveControllerBase
{
    /// <summary>The latest install, update or uninstall of every plugin type that had one.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PluginOperationDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PluginOperationDto>>> List(CancellationToken cancellationToken)
    {
        var latest = await operations.LatestPerTypeAsync(cancellationToken);
        return Ok(latest.Select(ToDto).ToList());
    }

    private static PluginOperationDto ToDto(PluginOperation operation) =>
        new(
            operation.Id,
            operation.PluginTypeId,
            operation.Kind,
            operation.Phase,
            operation.FromVersion,
            operation.ToVersion,
            operation.ReasonCode,
            operation.Reason,
            operation.StartedUtc,
            operation.ChangedUtc,
            operation.FinishedUtc,
            operation.WorkloadUpdateIntentId);
}
