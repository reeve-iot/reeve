using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

/// <summary>Operator-triggered re-discovery of one source. The POST only queues a job; the outcome, including a
/// timeout or an unreachable device, is a job state read from the GET, never a 503 or 504.</summary>
[ApiController]
[Route("api/devices/sources/{sourceId:guid}/rediscover")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DeviceRediscoveryController(IDeviceRediscoveryService rediscovery) : ReeveControllerBase
{
    [HttpPost]
    [Authorize(Policy = PermissionCodes.DevicesManage)]
    [ProducesResponseType<RediscoveryJobResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RediscoveryJobResponse>> Start(Guid sourceId, [FromBody] RediscoverRequest? request, CancellationToken cancellationToken)
    {
        try
        {
            var job = await rediscovery.StartAsync(sourceId, request ?? new RediscoverRequest(), cancellationToken);
            return Accepted($"/api/devices/sources/{sourceId}/rediscover/{job.Id}", job);
        }
        catch (LogicalDeviceForbiddenException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Physical device not found"));
        }
        catch (RedescribeNotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, CreateProblem(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
    }

    [HttpGet("{jobId:guid}")]
    [Authorize(Policy = PermissionCodes.DevicesView)]
    [ProducesResponseType<RediscoveryJobResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RediscoveryJobResponse>> Get(Guid sourceId, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            var job = await rediscovery.GetAsync(sourceId, jobId, cancellationToken);
            return job is null ? NotFound(CreateProblem(StatusCodes.Status404NotFound, "Re-discovery job not found")) : Ok(job);
        }
        catch (LogicalDeviceForbiddenException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
    }
}
