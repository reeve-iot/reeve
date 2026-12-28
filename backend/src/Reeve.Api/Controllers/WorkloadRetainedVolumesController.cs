using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Api.Controllers;

/// <summary>Retained-volume query + management. <c>GET ?pluginTypeId=</c> lists the install wizard's restore
/// candidates; bare <c>GET</c> lists all. Purge is destructive, so it escalates past the class-level authorization.</summary>
[ApiController]
[Route("api/workloads/retained-volumes")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
public sealed class WorkloadRetainedVolumesController(
    IRetainedVolumeService retainedVolumeService, IWorkloadProviderRegistry providerRegistry, IDeploymentCapabilities deploymentCapabilities)
    : ReeveControllerBase
{
    private readonly IRetainedVolumeService retainedVolumeService = retainedVolumeService;
    private readonly IWorkloadProviderRegistry providerRegistry = providerRegistry;

    /// <summary>With <paramref name="pluginTypeId"/>, lists that type's ACTIVE + UNCLAIMED rows (the wizard's restore
    /// candidates); claimed/purged/reattached rows are excluded. With none, lists every ACTIVE row.</summary>
    [HttpGet]
    [ProducesResponseType<RetainedVolumeListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<RetainedVolumeListResponse>> List(
        [FromQuery(Name = "pluginTypeId")] string? pluginTypeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<RetainedVolume> matches = string.IsNullOrWhiteSpace(pluginTypeId)
            ? await retainedVolumeService.ListActiveAsync(cancellationToken)
            : await retainedVolumeService.ListOfferableByPluginTypeAsync(pluginTypeId, cancellationToken);

        return Ok(new RetainedVolumeListResponse
        {
            Items = matches.Select(ToSummary).ToList(),
        });
    }

    /// <summary>Purge PHYSICALLY frees the volume's storage — destructive, so it escalates to
    /// <see cref="PermissionCodes.WorkloadsApprove"/>. Fail-closed: 409 if claimed or unfreeable, 404 if already gone.</summary>
    [HttpPost("{id:guid}/purge")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<RetainedVolumePurgeResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RetainedVolumePurgeResponse>> Purge(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Purging a retained volume is refused.");
        var result = await retainedVolumeService.TryPurgeAsync(id, DateTimeOffset.UtcNow, cancellationToken);

        return result.Kind switch
        {
            RetainedVolumePurgeOutcome.Purged => Ok(new RetainedVolumePurgeResponse
            {
                Id = id,
                PurgedAtUtc = result.PurgedAtUtc!.Value,
            }),
            RetainedVolumePurgeOutcome.NotFound => NotFound(CreateProblem(
                StatusCodes.Status404NotFound, "Retained volume not found (unknown, or already purged/reattached).")),
            RetainedVolumePurgeOutcome.Claimed => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                "This retained volume is currently being restored by another integration and cannot be purged. "
                + "Complete or abandon that restore first.")),
            _ => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                "The retained volume's storage could not be freed right now — nothing was deleted. Possible causes: "
                + "the provider's daemon or cluster is unreachable, a container still uses the volume, or no configured "
                + "provider owns this volume's naming scheme. Fix the cause and try again, or delete the volume manually.")),
        };
    }

    /// <summary>Marks the row handled so it stops being listed as active or offered for restore.
    /// Non-destructive, so it rides the class-level authorization gate. 404 if unknown or already inactive.</summary>
    [HttpPost("{id:guid}/reattach")]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reattach(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Marking a retained volume handled is refused.");
        var handled = await retainedVolumeService.TryMarkReattachedAsync(id, DateTimeOffset.UtcNow, cancellationToken);

        return handled
            ? NoContent()
            : NotFound(CreateProblem(
                StatusCodes.Status404NotFound, "Retained volume not found (unknown, or already purged/reattached)."));
    }

    private RetainedVolumeSummary ToSummary(RetainedVolume record) => new()
    {
        Id = record.Id,
        VolumeId = record.VolumeId,
        GroupId = record.GroupId,
        WorkloadId = record.WorkloadId,
        ResourceName = record.ResourceName,
        Criticality = record.Criticality.ToString(),
        CriticalityDescription = record.Description,
        Size = record.Size,
        Provider = providerRegistry.Describe(record.Provider).Label,
        SourceWorkloadInstanceId = record.SourceWorkloadInstanceId,
        RetainedAtUtc = record.RetainedAtUtc,
    };
}
