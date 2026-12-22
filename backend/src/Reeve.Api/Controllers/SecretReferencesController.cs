using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/secrets/references")]
[Authorize(Policy = PermissionCodes.SecretsBind)]
public sealed class SecretReferencesController(IBackendCluster cluster) : ReeveControllerBase
{
    [HttpPost("refresh")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Refresh() =>
        await cluster.Grains.GetGrain<IMaintenanceGrain>(0).RunNowAsync(SecretReferencesStep.Name) switch
        {
            StepRun.Completed => Accepted(),
            StepRun.Failed failed => StatusCode(StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, failed.Error)),
            _ => throw new UnreachableException($"The maintenance step '{SecretReferencesStep.Name}' is not registered."),
        };
}
