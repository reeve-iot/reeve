using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Preview;

namespace Reeve.Api.Controllers;

/// <summary>Install-wizard docker device-discovery: a one-shot helper container reads the host's
/// <c>/dev/serial/by-id</c>. Fail-closed on <see cref="WorkloadDeviceDiscoveryRequest.Acknowledged"/> — false runs nothing.</summary>
[ApiController]
[Route("api/workloads/device-discovery")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadDeviceDiscoveryController(
    IWorkloadDeviceDiscoveryService deviceDiscoveryService,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly IWorkloadDeviceDiscoveryService deviceDiscoveryService = deviceDiscoveryService;

    /// <summary>Every outcome returns 200 with honest <c>ok</c>/<c>ran</c> flags — a not-run result (unacknowledged
    /// request) is a valid state the wizard renders, not an HTTP error. Only the acknowledged call, the one that runs
    /// the helper, is refused while <c>PrivilegedInstall</c> is off.</summary>
    [HttpPost]
    [ProducesResponseType<WorkloadDeviceDiscoveryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadDeviceDiscoveryResponse>> Discover(
        [FromBody] WorkloadDeviceDiscoveryRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A device-discovery request body is required."));
        }

        if (request.Acknowledged)
        {
            deploymentCapabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Running device discovery is refused.");
        }

        var result = await deviceDiscoveryService.DiscoverDevicesAsync(request.Acknowledged, cancellationToken);
        return Ok(result);
    }
}
