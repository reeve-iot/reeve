using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Core;

namespace Reeve.Api.Controllers;

/// <summary>Drops the row of a workload whose teardown cannot complete. It takes the permission that guards
/// removing a workload, and what is left on the environment side is the operator's to clean up.</summary>
[ApiController]
[Route("api/workloads/{id:guid}/forget")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadForgetController(
    IWorkloadInstanceRepository repository,
    IWorkloadLifecycleService lifecycle,
    IActiveWorkloadIntentProvider intentProvider,
    IWorkloadClock clock,
    IOptions<WorkloadRepairsOptions> repairsOptions,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    /// <summary>Whether the workload can be forgotten now. 404 if unknown.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadForgetAvailabilityResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadForgetAvailabilityResponse>> GetAvailability(Guid id, CancellationToken cancellationToken)
    {
        var instance = await repository.GetByIdAsync(id, cancellationToken);
        if (instance is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found."));
        }

        if (instance.State != WorkloadInstanceState.Terminating)
        {
            return Ok(new WorkloadForgetAvailabilityResponse { WorkloadInstanceId = id, Available = false });
        }

        var eligibleAt = instance.LastTransitionAtUtc + repairsOptions.Value.StuckWarningAfter;
        var stuck = clock.UtcNow > eligibleAt;
        if (stuck && await intentProvider.GetActiveIntentIdAsync(instance.GroupInstanceId, cancellationToken) is not null)
        {
            return Ok(new WorkloadForgetAvailabilityResponse
            {
                WorkloadInstanceId = id,
                Available = false,
                Reason = UpdateInProgressMessage,
            });
        }

        return Ok(new WorkloadForgetAvailabilityResponse
        {
            WorkloadInstanceId = id,
            Available = stuck,
            EligibleAtUtc = stuck ? null : eligibleAt,
        });
    }

    /// <summary>Forgets a workload stuck in Terminating: deletes its row without touching its provider and answers
    /// what is left behind. 404 if there is no such row; any other refusal is 409 with the reason.</summary>
    [HttpPost]
    [ProducesResponseType<WorkloadForgetResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Forget(Guid id, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.WorkloadOperations, CapabilityCaller.Actor, "Forgetting a workload is refused.");
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        var result = await lifecycle.ForgetAsync(id, userId, cancellationToken);
        switch (result.Outcome)
        {
            case WorkloadForgetOutcome.Forgotten when result.LeftBehind is { } leftBehind:
                return Ok(ToResponse(leftBehind));
            case WorkloadForgetOutcome.NotFound:
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workload instance not found."));
            default:
                return Conflict(CreateProblem(StatusCodes.Status409Conflict, RefusalMessage(result)));
        }
    }

    private static WorkloadForgetResponse ToResponse(WorkloadForgetLeftBehind leftBehind)
    {
        return new WorkloadForgetResponse
        {
            WorkloadInstanceId = leftBehind.InstanceId,
            PluginInstanceId = leftBehind.GroupInstanceId,
            PluginTypeId = leftBehind.GroupId,
            WorkloadId = leftBehind.WorkloadId,
            Provider = leftBehind.Provider?.ToString(),
            Retention = leftBehind.Retention.ToString(),
            TerminatingSinceUtc = leftBehind.TerminatingSinceUtc,
            LastTeardownMessage = leftBehind.LastTeardownMessage,
            Volumes = leftBehind.Volumes
                .Select(volume => new WorkloadForgetVolume { VolumeId = volume.VolumeId, ResourceName = volume.ResourceName })
                .ToArray(),
            RestoreClaims = leftBehind.RestoreClaims,
            CredentialRevokeError = leftBehind.CredentialRevokeError,
        };
    }

    private const string UpdateInProgressMessage =
        "An update of this workload's plugin is still in progress. Abandon it first, or wait for it to end.";

    private static string RefusalMessage(WorkloadForgetResult result) => result.Outcome switch
    {
        WorkloadForgetOutcome.NotTearingDown =>
            $"This workload is {result.BlockingState}, not Terminating, so its teardown is not failing. Uninstall it instead.",
        WorkloadForgetOutcome.TeardownNotStuck =>
            $"This workload's teardown may still finish. It can be forgotten after {result.EligibleAtUtc:u}.",
        WorkloadForgetOutcome.UpdateInProgress =>
            UpdateInProgressMessage,
        _ => "The workload could not be forgotten.",
    };
}
