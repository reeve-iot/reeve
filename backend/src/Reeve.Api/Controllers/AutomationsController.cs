using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using ReeveWorkflow.Core.Execution;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using Reeve.Api.Http;
namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/automations")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
[NoResponseCompression]
public sealed class AutomationsController(IAutomationService automationService) : ReeveControllerBase
{
    private const string AutomationNotFoundMessage = "Automation not found";

    private readonly IAutomationService automationService = automationService;

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<AutomationSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<AutomationSummaryResponse>>> GetAutomations(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var automations = await automationService.GetAutomationsAsync(userId, cancellationToken);
        return Ok(automations);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<AutomationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationResponse>> GetAutomation(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var automation = await automationService.GetAutomationAsync(userId, id, cancellationToken);
            return Ok(automation);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
    }

    [HttpPost]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<AutomationResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationResponse>> CreateAutomation([FromBody] CreateAutomationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            var automation = await automationService.CreateAutomationAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetAutomation), new { id = automation.Id }, automation);
        }
        catch (AutomationInputBindingRefusedException exception)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, exception.Code, exception.Message));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workflow not found"));
        }
        catch (InvalidTriggerTypeException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<AutomationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationResponse>> UpdateAutomation(Guid id, [FromBody] UpdateAutomationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var automation = await automationService.UpdateAutomationAsync(userId, id, request, cancellationToken);
            return Ok(automation);
        }
        catch (AutomationInputBindingRefusedException exception)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, exception.Code, exception.Message));
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
        catch (WorkflowNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Workflow not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAutomation(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await automationService.DeleteAutomationAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
    }

    [HttpPut("{id:guid}/enabled")]
    [RefusesDeviceFilteredTokenSwitchingOn]
    [ProducesResponseType<AutomationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationResponse>> SetEnabled(Guid id, [FromBody] SetEnabledRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var automation = await automationService.SetEnabledAsync(userId, id, request.IsEnabled, cancellationToken);
            return Ok(automation);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
    }

    [HttpPut("{id:guid}/debug")]
    [RefusesDeviceFilteredTokenSwitchingOn]
    [ProducesResponseType<AutomationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationResponse>> SetDebugMode(Guid id, [FromBody] SetDebugModeRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var automation = await automationService.SetDebugModeAsync(userId, id, request.IsDebugMode, cancellationToken);
            return Ok(automation);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
    }

    [HttpPost("{id:guid}/triggers")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<AutomationTriggerResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationTriggerResponse>> AddTrigger(Guid id, [FromBody] CreateAutomationTriggerRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var trigger = await automationService.AddTriggerAsync(userId, id, request, cancellationToken);
            return Created($"api/automations/{id}/triggers/{trigger.Id}", trigger);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
        catch (InvalidTriggerTypeException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}/triggers/{triggerId:guid}")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<AutomationTriggerResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationTriggerResponse>> UpdateTrigger(Guid id, Guid triggerId, [FromBody] UpdateAutomationTriggerRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var trigger = await automationService.UpdateTriggerAsync(userId, id, triggerId, request, cancellationToken);
            return Ok(trigger);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
        catch (AutomationTriggerNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Trigger not found"));
        }
        catch (InvalidTriggerTypeException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}/triggers/{triggerId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteTrigger(Guid id, Guid triggerId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await automationService.DeleteTriggerAsync(userId, id, triggerId, cancellationToken);
            return NoContent();
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
        catch (AutomationTriggerNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Trigger not found"));
        }
    }

    /// <summary>Returns a paginated list of automation executions. <paramref name="skip"/> and
    /// <paramref name="take"/> default to 0/50.</summary>
    [HttpGet("{id:guid}/executions")]
    [ProducesResponseType<PagedWorkflowExecutionsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PagedWorkflowExecutionsResponse>> GetExecutions(
        Guid id,
        [FromQuery] bool? hasErrors,
        [FromQuery] string? status,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var result = await automationService.GetExecutionsPagedAsync(userId, id, skip, take, hasErrors, status, cancellationToken);
            return Ok(result);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
    }

    [HttpGet("{id:guid}/executions/{executionId:guid}")]
    [ProducesResponseType<WorkflowExecutionDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowExecutionDetailResponse>> GetExecution(Guid id, Guid executionId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var execution = await automationService.GetExecutionAsync(userId, id, executionId, cancellationToken);
            return Ok(execution);
        }
        catch (AutomationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, AutomationNotFoundMessage));
        }
        catch (WorkflowExecutionNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Execution not found"));
        }
    }
}
