using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/utility/tariffs")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class UtilityTariffsController(ITariffService tariffService) : ReeveControllerBase
{
    private readonly ITariffService tariffService = tariffService;

    #region Plans

    [HttpGet]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<IReadOnlyCollection<TariffPlanSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<TariffPlanSummaryResponse>>> GetTariffPlans(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        return Ok(await tariffService.GetPlansAsync(userId, cancellationToken));
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<TariffPlanResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TariffPlanResponse>> GetTariffPlan(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.GetPlanAsync(userId, id, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    [HttpPost]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffPlanResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffPlanResponse>> CreateTariffPlan([FromBody] CreateTariffPlanRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            var result = await tariffService.CreatePlanAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetTariffPlan), new { id = result.Id }, result);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffPlanResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffPlanResponse>> UpdateTariffPlan(Guid id, [FromBody] UpdateTariffPlanRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpdatePlanAsync(userId, id, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteTariffPlan(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            await tariffService.DeletePlanAsync(userId, id, cancellationToken);
            return NoContent();
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    [HttpPost("{id:guid}/duplicate")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffPlanResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TariffPlanResponse>> DuplicateTariffPlan(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            var result = await tariffService.DuplicatePlanAsync(userId, id, cancellationToken);
            return CreatedAtAction(nameof(GetTariffPlan), new { id = result.Id }, result);
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    #endregion

    #region Variables

    [HttpGet("{id:guid}/variables")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<IReadOnlyCollection<TariffVariableResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyCollection<TariffVariableResponse>>> GetVariables(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.GetVariablesAsync(userId, id, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    [HttpPut("{id:guid}/variables/{variableId:guid?}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffVariableResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffVariableResponse>> UpsertVariable(Guid id, Guid? variableId, [FromBody] UpsertTariffVariableRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertVariableAsync(userId, id, variableId, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}/variables/{variableId:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteVariable(Guid id, Guid variableId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            await tariffService.DeleteVariableAsync(userId, id, variableId, cancellationToken);
            return NoContent();
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffVariableNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff variable not found"));
        }
    }

    #endregion

    #region Formula

    [HttpGet("{id:guid}/formula")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<TariffFormulaResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TariffFormulaResponse>> GetFormula(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.GetFormulaAsync(userId, id, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffFormulaNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff formula not found"));
        }
    }

    [HttpPut("{id:guid}/formula")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffFormulaResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffFormulaResponse>> UpsertFormula(Guid id, [FromBody] UpsertTariffFormulaRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertFormulaAsync(userId, id, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPost("validate-formula")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<ValidateFormulaResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ValidateFormulaResponse>> ValidateFormula([FromBody] ValidateFormulaRequest request, CancellationToken cancellationToken)
    {
        return Ok(await tariffService.ValidateFormulaAsync(request, cancellationToken));
    }

    #endregion

    #region Components

    [HttpGet("{id:guid}/components")]
    [Authorize(Policy = PermissionCodes.UtilityView)]
    [ProducesResponseType<IReadOnlyCollection<TariffComponentResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyCollection<TariffComponentResponse>>> GetComponents(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            var plan = await tariffService.GetPlanAsync(userId, id, cancellationToken);
            return Ok(plan.Components);
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
    }

    [HttpPost("{id:guid}/components")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffComponentResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffComponentResponse>> CreateComponent(Guid id, [FromBody] UpsertTariffComponentRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertComponentAsync(userId, id, null, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}/components/{componentId:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<TariffComponentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TariffComponentResponse>> UpdateComponent(Guid id, Guid componentId, [FromBody] UpsertTariffComponentRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertComponentAsync(userId, id, componentId, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffComponentNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff component not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}/components/{componentId:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteComponent(Guid id, Guid componentId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            await tariffService.DeleteComponentAsync(userId, id, componentId, cancellationToken);
            return NoContent();
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffComponentNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff component not found"));
        }
    }

    #endregion

    #region Scheduled Rules

    [HttpPost("{id:guid}/variables/{variableId:guid}/rules")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<ScheduledCoefficientRuleResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ScheduledCoefficientRuleResponse>> CreateScheduledRule(Guid id, Guid variableId, [FromBody] UpsertScheduledCoefficientRuleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertRuleAsync(userId, id, variableId, null, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffVariableNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff variable not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}/variables/{variableId:guid}/rules/{ruleId:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType<ScheduledCoefficientRuleResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ScheduledCoefficientRuleResponse>> UpdateScheduledRule(Guid id, Guid variableId, Guid ruleId, [FromBody] UpsertScheduledCoefficientRuleRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await tariffService.UpsertRuleAsync(userId, id, variableId, ruleId, request, cancellationToken));
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffVariableNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff variable not found"));
        }
        catch (ScheduledCoefficientRuleNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scheduled rule not found"));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpDelete("{id:guid}/variables/{variableId:guid}/rules/{ruleId:guid}")]
    [Authorize(Policy = PermissionCodes.UtilityManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteScheduledRule(Guid id, Guid variableId, Guid ruleId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            await tariffService.DeleteRuleAsync(userId, id, variableId, ruleId, cancellationToken);
            return NoContent();
        }
        catch (TariffPlanNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff plan not found"));
        }
        catch (TariffVariableNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Tariff variable not found"));
        }
        catch (ScheduledCoefficientRuleNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scheduled rule not found"));
        }
    }

    #endregion
}
