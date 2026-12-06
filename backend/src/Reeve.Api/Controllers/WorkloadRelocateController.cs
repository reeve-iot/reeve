using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Core.Relocate;

using Reeve.Workloads.Domain.DesiredSpec;
namespace Reeve.Api.Controllers;

/// <summary>Operator-facing relocate-workload surface: edits the workload's nodeSelector, plans which volumes stay bound
/// to their node, and executes the move. Deletes no volume; gated on <see cref="PermissionCodes.WorkloadsApprove"/> because it moves a running workload.</summary>
[ApiController]
[Route("api/workloads/{id:guid}/relocate")]
[Authorize(Policy = PermissionCodes.WorkloadsApprove)]
public sealed class WorkloadRelocateController(
    IWorkloadRelocateService relocateService,
    ILogger<WorkloadRelocateController> logger,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    private readonly IWorkloadRelocateService relocateService = relocateService;
    private readonly ILogger<WorkloadRelocateController> logger = logger;

    /// <summary>Computes the relocate plan for the supplied nodeSelector, listing the volumes provably bound to a node
    /// the new selector excludes. Read-only.</summary>
    [HttpPost("plan")]
    [ProducesResponseType<RelocatePlanResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Plan(Guid id, [FromBody] RelocateRequest request, CancellationToken cancellationToken)
    {
        var selector = Normalize(request?.NodeSelector);
        if (SelectorRefusal(id, selector) is { } refused)
        {
            return refused;
        }

        var plan = await relocateService.PlanRelocateAsync(id, selector, cancellationToken);
        if (plan is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found."));
        }

        return Ok(ToResponse(plan));
    }

    /// <summary>Executes the relocate: writes the new selector and triggers a redeploy. Node-bound volumes stay where
    /// they are and are named in the response; moving their data is the operator's job.</summary>
    [HttpPost("execute")]
    [ProducesResponseType<RelocateExecuteResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Execute(Guid id, [FromBody] RelocateExecuteRequest request, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Relocating a workload is refused.");
        var selector = Normalize(request?.NodeSelector);
        if (SelectorRefusal(id, selector) is { } refused)
        {
            return refused;
        }

        var result = await relocateService.ExecuteRelocateAsync(id, selector, cancellationToken);

        return result.Outcome switch
        {
            RelocateOutcome.Relocated => Ok(new RelocateExecuteResponse
            {
                WorkloadInstanceId = id,
                NewNodeSelector = result.Plan?.NewNodeSelector ?? selector,
                NodeBoundVolumes = ToResponse(result.Plan?.NodeBoundVolumes ?? []),
                RedeployTriggered = result.RedeployTriggered,
            }),

            RelocateOutcome.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found.")),

            RelocateOutcome.NotMutable => Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict,
                "NotMutable",
                "The workload instance cannot be relocated in its current state.")),

            RelocateOutcome.SelectorNotRepresentable => Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict,
                "SelectorNotRepresentable",
                "This workload does not declare enough nodeSelector parameters to express the requested placement — relocation aborted, nothing was changed.")),

            RelocateOutcome.AdoptedClaimNotRelocatable => Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict,
                "AdoptedClaimNotRelocatable",
                "This workload is restoring a retained volume that is node-bound and cannot be moved — relocation aborted, nothing was changed. Uninstall and reinstall on the target node to move the retained data.")),

            RelocateOutcome.RelocateNotSupportedByProvider => Conflict(CreateProblemWithCode(
                StatusCodes.Status409Conflict,
                "RelocateIsKubernetesOnly",
                "Relocation is only available for Kubernetes-managed workloads — the current provider does not manage placement. Nothing was changed.")),

            RelocateOutcome.HostRefused => UnprocessableEntity(CreateProblem(
                StatusCodes.Status422UnprocessableEntity,
                result.Error ?? "The host refused this workload's bootstrap. Nothing was changed.")),

            _ => StatusCode(StatusCodes.Status500InternalServerError,
                CreateProblem(StatusCodes.Status500InternalServerError, "Unexpected relocate outcome.")),
        };
    }

    private BadRequestObjectResult? SelectorRefusal(Guid id, IReadOnlyDictionary<string, string> selector)
    {
        var problems = WorkloadNodeSelectorGrammar.DescribeInvalidLabels(selector);
        if (WorkloadNodeSelectorGrammar.RefusalMessage(problems) is not { } refusal)
        {
            return null;
        }

        logger.LogWarning(
            "workloads.relocate: instance={InstanceId} refused — the submitted node selector is not a legal Kubernetes placement (nothing planned or mutated). {Problems}",
            id, string.Join(" ", problems));

        return BadRequest(CreateProblemWithCode(
            StatusCodes.Status400BadRequest, "InvalidNodeSelector", refusal));
    }

    private static Dictionary<string, string> Normalize(IReadOnlyDictionary<string, string>? selector)
        => selector is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(selector, StringComparer.Ordinal);

    private static RelocatePlanResponse ToResponse(RelocatePlan plan) => new()
    {
        WorkloadInstanceId = plan.InstanceId,
        NewNodeSelector = plan.NewNodeSelector,
        NodeBoundVolumes = ToResponse(plan.NodeBoundVolumes),
        UnverifiedVolumes = plan.UnverifiedVolumes.Select(v => new UnverifiedVolumeResponse
        {
            VolumeId = v.VolumeId,
            Criticality = v.Criticality.ToString(),
            Description = v.Description,
            PvcName = v.PvcName,
        }).ToList(),
    };

    private static List<NodeBoundVolumeResponse> ToResponse(IReadOnlyList<NodeBoundVolume> volumes)
        => volumes.Select(v => new NodeBoundVolumeResponse
        {
            VolumeId = v.VolumeId,
            Criticality = v.Criticality.ToString(),
            Description = v.Description,
            PvcName = v.PvcName,
            BoundNode = v.BoundNode,
        }).ToList();
}
