using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/system/background-work")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.HomeManage)]
public sealed class SystemBackgroundWorkController(IBackendCluster cluster) : ReeveControllerBase
{
    [HttpGet]
    public async Task<ActionResult<SystemBackgroundWorkResponse>> Get()
    {
        var steps = await cluster.Grains.GetGrain<IMaintenanceGrain>(0).GetStatusAsync();
        return Ok(new SystemBackgroundWorkResponse(
            [.. steps.Select(step => new SystemBackgroundWorkStep(
                step.Name, step.Running, step.LastSuccess, step.FailingSince, step.LastError, step.NextDue))]));
    }
}
