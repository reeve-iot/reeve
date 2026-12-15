using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using WorkloadUpdateDiffResponse = Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse;
using WorkloadUpdateParkedResponse = Reeve.Contracts.Workloads.WorkloadUpdateParkedResponse;

namespace Reeve.Api.Controllers;

/// <summary>Operator-facing workload-update endpoints. All require <see cref="PermissionCodes.IntegrationsManage"/>;
/// abandon and the plugin roll's actions additionally require <see cref="PermissionCodes.WorkloadsApprove"/>, since ASP.NET Core requires BOTH when a method-level <c>[Authorize]</c> sits under a controller-level one.</summary>
[ApiController]
[Route("api/workloads/updates")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadUpdatesController(
    IWorkloadUpdateReadService readService,
    IWorkloadUpdateIntentRepository intentRepository,
    IWorkloadUpdateAbandonService abandonService,
    Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService reviewService,
    Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore parkStore,
    IPluginRollActions rollActions,
    Reeve.Application.Plugins.IPluginMarketplaceService marketplaceService,
    IDeploymentCapabilities deploymentCapabilities,
    IWorkloadInstanceRepository workloadInstances,
    ILogger<WorkloadUpdatesController> logger) : ReeveControllerBase
{
    private readonly IWorkloadUpdateReadService readService = readService;
    private readonly IWorkloadUpdateAbandonService abandonService = abandonService;

    /// <summary>Builds the read-only privilege diff preview for an update candidate; stages no intent.
    /// A blocked diff returns 200 with <c>ok=false</c>; an unknown plugin instance returns 404.</summary>
    [HttpGet("preview")]
    [ProducesResponseType<WorkloadUpdateDiffResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadUpdateDiffResponse>> Preview(
        [FromQuery(Name = "pluginInstanceId")] Guid pluginInstanceId,
        [FromQuery(Name = "toVersion")][MaxLength(256)] string toVersion,
        CancellationToken cancellationToken)
    {
        if (pluginInstanceId == Guid.Empty || string.IsNullOrWhiteSpace(toVersion) || toVersion.Length > 256)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A pluginInstanceId and toVersion (max 256 chars) are required to preview an update diff."));
        }

        var review = await reviewService.ReviewTypeForInstanceAsync(pluginInstanceId, toVersion.Trim(), cancellationToken: cancellationToken);
        if (review is null) return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin instance not found."));
        return Ok(review.Response);
    }

    /// <summary>Lists the active and recent update intents for a plugin instance (phase progress).
    /// A missing/empty id returns 400.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadUpdateStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadUpdateStatusResponse>> Status(
        [FromQuery(Name = "pluginInstanceId")] Guid pluginInstanceId,
        CancellationToken cancellationToken)
    {
        if (pluginInstanceId == Guid.Empty)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A pluginInstanceId is required to list update intents."));
        }

        var result = await readService.GetStatusAsync(pluginInstanceId, cancellationToken: cancellationToken);
        return Ok(result);
    }

    /// <summary>Returns one update intent's detail and its current stage status/detail. Unknown id returns 404.</summary>
    [HttpGet("{intentId:guid}")]
    [ProducesResponseType<WorkloadUpdateIntentDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkloadUpdateIntentDetailResponse>> Intent(
        Guid intentId,
        CancellationToken cancellationToken)
    {
        var result = await readService.GetIntentAsync(intentId, cancellationToken);
        if (result is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Update intent not found."));
        }

        var intent = await intentRepository.GetByIdAsync(intentId, cancellationToken);
        return Ok(new WorkloadUpdateIntentDetailResponse
        {
            Id = result.Id,
            GroupInstanceId = result.GroupInstanceId,
            FromVersion = result.FromVersion,
            ToVersion = result.ToVersion,
            Phase = result.Phase,
            CurrentStage = result.CurrentStage,
            Direction = result.Direction,
            Outcome = result.Outcome,
            IsTerminal = result.IsTerminal,
            Error = result.Error,
            WalkFault = result.WalkFault,
            WalkFaultSinceUtc = result.WalkFaultSinceUtc,
            CreatedAtUtc = result.CreatedAtUtc,
            PhaseEnteredAtUtc = result.PhaseEnteredAtUtc,
            CompletedAtUtc = result.CompletedAtUtc,
            FromDigests = result.FromDigests,
            ToDigests = result.ToDigests,
            Steps = result.Steps,
            Evidence = result.Evidence,
            PointOfNoReturn = result.PointOfNoReturn,
            CurrentStageStatus = ReadCurrentStageStatus(intent, result.CurrentStage),
            CohortSize = intent?.CohortSize,
        });
    }

    private static WorkloadUpdateStageStatusDto? ReadCurrentStageStatus(
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadUpdateIntent? intent,
        string? currentStage)
    {
        if (intent is null || string.IsNullOrWhiteSpace(currentStage)) return null;

        var reading = intent.ReadStageJournal();
        if (reading.Verdict != Reeve.Workloads.Abstractions.Domain.Entities.Documents.WorkloadDocumentVerdict.Value
            || reading.Value is not { Entries.Count: > 0 } journal)
        {
            return null;
        }

        var entry = journal.Entries[^1];
        return string.Equals(entry.StageId, currentStage, StringComparison.Ordinal)
            ? new WorkloadUpdateStageStatusDto { State = entry.State.ToString(), Detail = entry.Detail }
            : null;
    }

    /// <summary>Returns the version held back awaiting approval, with why and when, so the UI can link to
    /// the preview-diff and approve actions. 204 when nothing is parked; a missing/empty id returns 400.</summary>
    [HttpGet("parked")]
    [ProducesResponseType<WorkloadUpdateParkedResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadUpdateParkedResponse>> Parked(
        [FromQuery(Name = "pluginInstanceId")] Guid pluginInstanceId,
        CancellationToken cancellationToken)
    {
        if (pluginInstanceId == Guid.Empty)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest,
                "A pluginInstanceId is required to read parked-update info."));
        }

        var result = await parkStore.GetParkedAsync(pluginInstanceId, cancellationToken);
        return result is null ? NoContent() : Ok(result);
    }

    /// <summary>The operator escape from a wedged update intent, which otherwise holds the active-intent
    /// index open and freezes every mutation on the plugin instance until someone edits the database. Past the point of
    /// no return, an abandon of a walk that has been failing for a minute is recorded (200, with the library's message)
    /// and the walk ends the update where it stands; a younger fault answers 409 with the time from which an abandon is taken.</summary>
    [HttpPost("{intentId:guid}/abandon")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<WorkloadUpdateAbandonResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WorkloadUpdateAbandonResponse>> Abandon(
        Guid intentId,
        CancellationToken cancellationToken)
    {
        if (!await UpdatesAnApplicationAsync(intentId, cancellationToken))
            deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Abandoning a plugin update is refused.");
        var actorUserId = TryGetCurrentUserId(out var uid) ? uid : (Guid?)null;
        var result = await abandonService.AbandonAsync(intentId, actorUserId, cancellationToken);
        if (result.Status == WorkloadUpdateAbandonStatus.Abandoned)
        {
            try
            {
                await marketplaceService.RecordRolloutAbandonedAsync(
                    intentId, result.Outcome == WorkloadUpdateOutcome.InProgress, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Update intent {IntentId} was abandoned but the auto-update subscription could not record it; the sweep reconciles it.", intentId);
            }
        }

        return result.Status switch
        {
            WorkloadUpdateAbandonStatus.Abandoned => Ok(new WorkloadUpdateAbandonResponse
            {
                IntentId = result.IntentId!.Value,
                Phase = result.Phase!,
                CurrentStage = result.CurrentStage,
                Direction = result.Direction!.Value.ToString(),
                Outcome = result.Outcome!.Value.ToString(),
                IsTerminal = result.IsTerminal,
                Message = result.Message,
            }),
            WorkloadUpdateAbandonStatus.NotFound =>
                NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Message)),
            _ => Conflict(CreateProblem(StatusCodes.Status409Conflict, result.Message)),
        };
    }

    private async Task<bool> UpdatesAnApplicationAsync(Guid intentId, CancellationToken cancellationToken)
    {
        var intent = await intentRepository.GetByIdAsync(intentId, cancellationToken);
        if (intent is null) return false;
        var rows = await workloadInstances.ListByPluginInstanceAsync(intent.GroupInstanceId, cancellationToken);
        return rows.Count > 0 && Reeve.Infrastructure.Applications.ApplicationTypeCatalog.IsApplicationTypeId(rows[0].GroupId);
    }

    /// <summary>The update's plugin roll as the walk reads it, with the <c>haltId</c> a Retry must name. 404 when the
    /// update is unknown or its plugin type's roll belongs to another update.</summary>
    [HttpGet("{intentId:guid}/roll")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<PluginRollResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginRollResponse>> Roll(Guid intentId, CancellationToken cancellationToken)
    {
        var result = await rollActions.ReadAsync(intentId, cancellationToken);
        return result.Status == PluginRollActionStatus.Ok
            ? Ok(result.Roll)
            : NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Message));
    }

    /// <summary>Ends a halt once its cause is fixed. The body names the halt the operator was shown; a halt that
    /// changed since answers 409 with <c>currentHaltId</c>, and an unfinished turn's fence with <c>notBeforeUtc</c>.</summary>
    [HttpPost("{intentId:guid}/roll/retry")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<PluginRollActionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginRollActionResponse>> RetryRoll(
        Guid intentId,
        [FromBody] PluginRollRetryRequest request,
        CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Retrying a plugin update is refused.");
        if (request is null || request.HaltId == Guid.Empty)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A haltId is required to retry a halt."));
        }

        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Retry is recorded against a user."));
        }

        return Answer(intentId, await rollActions.RetryAsync(intentId, request.HaltId, actorUserId, cancellationToken));
    }

    /// <summary>Ends the update where it stands: the plugin roll fails on its next call and the update ends
    /// rollback-failed with nothing undone. An update that completes first is not given up.</summary>
    [HttpPost("{intentId:guid}/roll/give-up")]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<PluginRollActionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginRollActionResponse>> GiveUpRoll(Guid intentId, CancellationToken cancellationToken)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Giving up a plugin update is refused.");
        if (!TryGetCurrentUserId(out var actorUserId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Give up is recorded against a user."));
        }

        return Answer(intentId, await rollActions.GiveUpAsync(intentId, actorUserId, cancellationToken));
    }

    private ActionResult<PluginRollActionResponse> Answer(Guid intentId, PluginRollActionResult result)
    {
        switch (result.Status)
        {
            case PluginRollActionStatus.Ok:
                return Ok(new PluginRollActionResponse { IntentId = intentId, Message = result.Message, Roll = result.Roll });
            case PluginRollActionStatus.NotFound:
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, result.Message));
            default:
                var problem = CreateProblem(StatusCodes.Status409Conflict, result.Message);
                problem.Extensions["currentHaltId"] = result.CurrentHaltId;
                problem.Extensions["notBeforeUtc"] = result.NotBeforeUtc;
                return Conflict(problem);
        }
    }
}
