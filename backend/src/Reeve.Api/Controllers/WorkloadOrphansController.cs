using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Providers.Docker.Orphans;

namespace Reeve.Api.Controllers;

/// <summary>Workload containers this installation owns but has no database row for, and how to remove them.
/// List needs <c>integrations.manage</c>; the irreversible purge needs the stricter <c>workloads.approve</c>.</summary>
[ApiController]
[Route("api/workloads/orphans")]
[Authorize]
public sealed class WorkloadOrphansController(
    IDockerWorkloadOrphanService orphanService,
    ILogger<WorkloadOrphansController> logger,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    /// <summary>Lists orphaned workload instances. Answers 503 (never an empty list) when the daemon can't be
    /// inspected — "I could not look" must not be reported as "there is nothing there".</summary>
    [HttpGet]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        try
        {
            var orphans = await orphanService.DetectAsync(cancellationToken);
            return Ok(orphans);
        }
        catch (WorkloadOrphanProviderUnreachableException ex)
        {
            logger.LogWarning(ex, "Container runtime could not be inspected for stranded workloads");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, ex.Message));
        }
    }

    /// <summary>Force-removes every container for <paramref name="instanceId"/> (already non-orphan → 404).
    /// <paramref name="acknowledgeForeignInstallation"/> is required to remove a differently-labelled group, else 409.</summary>
    [HttpDelete("{instanceId:guid}")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Purge(
        Guid instanceId,
        [FromQuery(Name = "acknowledgeForeignInstallation")] bool acknowledgeForeignInstallation,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Purging an orphaned workload is refused.");
        try
        {
            var removed = await orphanService.PurgeAsync(instanceId, acknowledgeForeignInstallation, cancellationToken);
            return removed == 0
                ? NotFound(CreateProblem(
                    StatusCodes.Status404NotFound,
                    $"No orphaned workload containers found for instance {instanceId}."))
                : Ok(new { instanceId, removedContainers = removed });
        }
        catch (WorkloadOrphanForeignInstallationException ex)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, ex.Message));
        }
        catch (WorkloadOrphanProviderUnreachableException ex)
        {
            logger.LogWarning(ex, "Container runtime could not be inspected for stranded workloads");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, ex.Message));
        }
    }
}
