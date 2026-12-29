using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Core.Adoption;

namespace Reeve.Api.Controllers;

/// <summary>The operator-facing workload-adoption surface: detect, then force-adopt. Adopt takes over a workload with a
/// <c>force:true</c> SSA or removes that of another installation, so it takes the stricter permission.</summary>
[ApiController]
[Route("api/workloads/adoption")]
public sealed class WorkloadAdoptionController(IWorkloadAdoptionService adoptionService, IWorkloadProviderSwitchGate switchGate, IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly IWorkloadAdoptionService adoptionService = adoptionService;

    /// <summary>Lists adoptable candidates, grouped by instance label. Detection is always by label, never a
    /// reconstructed name.</summary>
    [HttpGet]
    [Authorize(Policy = PermissionCodes.IntegrationsManage)]
    [ProducesResponseType<IEnumerable<AdoptionCandidate>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<AdoptionCandidate>>> Detect(CancellationToken cancellationToken)
    {
        var candidates = await adoptionService.DetectAsync(cancellationToken);
        return Ok(candidates);
    }

    /// <summary>Verifies ownership evidence and, only when it verifies, force-adopts the candidate identified by
    /// its instance label. A workload labelled <c>reeve-iot.dev/managed-by: operator</c> keeps running and becomes managed.
    /// The workload of another installation is deleted; its volume claims are kept and recorded as retained volumes.</summary>
    [HttpPost("{instanceLabel}/adopt")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<AdoptionResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<AdoptionResult>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Adopt(
        string instanceLabel,
        [FromBody] AdoptWorkloadRequest request,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Force adoption of a workload is refused.");
        request ??= new AdoptWorkloadRequest();

        await switchGate.EnsureNoneAsync(cancellationToken);

        var candidates = await adoptionService.DetectAsync(cancellationToken);
        var candidate = candidates.FirstOrDefault(c =>
            string.Equals(c.InstanceLabel, instanceLabel, System.StringComparison.Ordinal));
        if (candidate is null)
        {
            return NotFound(CreateProblem(
                StatusCodes.Status404NotFound,
                "No adoptable workload with that instance label was detected."));
        }

        var evidence = new AdoptionEvidence
        {
            ExpectedLabels = request.ExpectedLabels ?? new Dictionary<string, string>(System.StringComparer.Ordinal),
            ExpectedImage = request.ExpectedImage,
            ExpectedPvcNames = request.ExpectedPvcNames ?? [],
        };

        var result = await adoptionService.AdoptAsync(candidate, evidence, cancellationToken);

        return result.Outcome switch
        {
            AdoptionOutcome.Adopted => Ok(result),

            AdoptionOutcome.EvidenceNotVerified => BadRequest(result),

            AdoptionOutcome.ProviderUnreachable => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                result.Message ?? "The provider was unreachable during adoption — retry later.")),

            AdoptionOutcome.Error => Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                result.Message ?? "Adoption failed while taking ownership of the resources.")),

            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected adoption outcome.")),
        };
    }
}
