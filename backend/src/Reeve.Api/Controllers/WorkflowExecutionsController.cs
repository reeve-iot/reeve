using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Workflows;

namespace Reeve.Api.Controllers;

/// <summary>Admin-only view of ALL executions across ALL users — gated by AuditView, not
/// AutomationsManage, since it crosses user ownership; users see their own via GET .../executions.</summary>
[ApiController]
[Route("api/workflows/executions")]
[Authorize(Policy = PermissionCodes.AuditView)]
public sealed class WorkflowExecutionsController(
    WorkflowExecutionRuns executions,
    WorkflowRunCanceller canceller,
    IPluginBlockTypeIds pluginBlocks,
    ILiveRunsUsingBlocks liveRuns) : ReeveControllerBase
{
    public const string AppliedFiltersHeader = "Reeve-Applied-Filters";

    /// <summary>Lists workflow executions with optional filters. <c>status</c> may repeat; a run matches any of them.
    /// <c>pluginTypeId</c> keeps the live runs that use the plugin's blocks, judged by the same query as the uninstall
    /// wait, with the block ids this replica, its retirement and its peers' reports know. The
    /// <c>Reeve-Applied-Filters</c> header names the filters applied, so a caller can tell which filters the
    /// replica applied.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<WorkflowExecutionSummaryResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<WorkflowExecutionSummaryResponse>>> ListExecutions(
        [FromQuery] Guid? workflowId = null,
        [FromQuery] string[]? status = null,
        [FromQuery] string? pluginTypeId = null,
        [FromQuery] DateTimeOffset? fromUtc = null,
        [FromQuery] DateTimeOffset? toUtc = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var statusFilter = new List<WorkflowExecutionStateStatus>();
        foreach (var value in (status ?? []).Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var name = Enum.GetNames<WorkflowExecutionStateStatus>()
                .FirstOrDefault(candidate => string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name is null)
                return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Invalid status value: {value}"));
            statusFilter.Add(Enum.Parse<WorkflowExecutionStateStatus>(name));
        }

        IReadOnlyCollection<Guid>? executionIds = null;
        if (!string.IsNullOrWhiteSpace(pluginTypeId))
        {
            var blockTypeIds = await pluginBlocks.ReadAsync(pluginTypeId.Trim(), cancellationToken);
            var runs = await liveRuns.ListAsync(blockTypeIds, cancellationToken);
            executionIds = runs.Select(run => run.ExecutionId).ToArray();
        }

        var filter = new WorkflowExecutionFilter(
            workflowId, statusFilter.Count > 0 ? [.. statusFilter.Distinct()] : null, executionIds, fromUtc, toUtc);
        var rows = await executions.ListAsync(filter, page, pageSize, cancellationToken);
        Response.Headers[AppliedFiltersHeader] = string.Join(", ", AppliedFilters(workflowId, statusFilter.Count > 0, executionIds is not null, fromUtc, toUtc));
        return Ok(rows.Select(MapToSummary).ToList());
    }

    /// <summary>Gets a single execution by ID.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<WorkflowExecutionStateDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowExecutionStateDetailResponse>> GetExecution(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var row = await executions.FindAsync(id, cancellationToken);
        if (row == null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Execution not found."));

        return Ok(MapToDetail(row));
    }

    /// <summary>Cancels a running, sleeping, or waiting execution via a CAS transition to Cancelled;
    /// returns 409 if it is already in a terminal state.</summary>
    [HttpPost("{id:guid}/cancel")]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelExecution(Guid id, CancellationToken cancellationToken = default) =>
        CancelOutcome(await canceller.CancelAsync(id, ofWorkflowId: null, cancellationToken));

    internal static IActionResult CancelOutcome(WorkflowRunCancelResult result) => result.Outcome switch
    {
        WorkflowRunCancelOutcome.Cancelled => new NoContentResult(),
        WorkflowRunCancelOutcome.NotFound => new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, "Execution not found.")),
        WorkflowRunCancelOutcome.AlreadyEnded => new ConflictObjectResult(CreateProblem(StatusCodes.Status409Conflict,
            $"Execution is already in terminal status '{result.EndedStatus}' and cannot be cancelled.")),
        _ => new ConflictObjectResult(CreateProblem(StatusCodes.Status409Conflict,
            "Execution status changed concurrently. Retry if still non-terminal.")),
    };

    private static IEnumerable<string> AppliedFilters(
        Guid? workflowId, bool status, bool pluginTypeId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc)
    {
        if (workflowId is not null)
            yield return nameof(workflowId);
        if (status)
            yield return nameof(status);
        if (pluginTypeId)
            yield return nameof(pluginTypeId);
        if (fromUtc is not null)
            yield return nameof(fromUtc);
        if (toUtc is not null)
            yield return nameof(toUtc);
    }

    internal static WorkflowExecutionSummaryResponse MapToSummary(WorkflowExecutionStateRow row) => new(
        ExecutionId: row.ExecutionId,
        WorkflowId: row.WorkflowId,
        WorkflowVersion: row.WorkflowVersion,
        Status: row.Status.ToString(),
        CurrentBlockPath: row.CurrentBlockPath,
        TriggerSource: row.TriggerSource,
        StartedAtUtc: row.StartedAtUtc,
        CompletedAtUtc: row.CompletedAtUtc,
        LastTransitionUtc: row.LastTransitionUtc,
        WaitUntilUtc: row.WaitUntilUtc,
        WaitForEventKey: row.WaitForEventKey,
        FailureReason: row.FailureReason);

    private static WorkflowExecutionStateDetailResponse MapToDetail(WorkflowExecutionStateRow row) => new(
        ExecutionId: row.ExecutionId,
        WorkflowId: row.WorkflowId,
        WorkflowVersion: row.WorkflowVersion,
        Status: row.Status.ToString(),
        CurrentBlockPath: row.CurrentBlockPath,
        TriggerSource: row.TriggerSource,
        StartedAtUtc: row.StartedAtUtc,
        CompletedAtUtc: row.CompletedAtUtc,
        LastTransitionUtc: row.LastTransitionUtc,
        WaitUntilUtc: row.WaitUntilUtc,
        WaitForEventKey: row.WaitForEventKey,
        FailureReason: row.FailureReason,
        OwnedByReplicaId: row.OwnedByReplicaId,
        Version: row.Version);
}
