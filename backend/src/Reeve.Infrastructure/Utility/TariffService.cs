using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Globalization;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class TariffService(ReeveDbContext dbContext, IFormulaEngine formulaEngine, ISystemClock clock, ReeveReadDbContext? readDbContext = null) : ITariffService
{
    private readonly ReeveDbContext readDbContext = readDbContext ?? dbContext;

    public async Task<IReadOnlyCollection<TariffPlanSummaryResponse>> GetPlansAsync(Guid userId, CancellationToken ct = default)
    {
        var plans = await readDbContext.TariffPlans
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync(ct);

        return plans.Select(p => new TariffPlanSummaryResponse(
            p.Id,
            p.Name,
            p.UtilityType.ToString(),
            p.Currency,
            p.Mode.ToString(),
            p.UpdatedAtUtc)).ToList();
    }

    public async Task<TariffPlanResponse> GetPlanAsync(Guid userId, Guid planId, CancellationToken ct = default)
    {
        var plan = await readDbContext.TariffPlans
            .AsNoTracking()
            .Include(p => p.Variables)
            .ThenInclude(v => v.Rules)
            .Include(p => p.Components)
            .Include(p => p.Formula)
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        return MapToResponse(plan);
    }

    public async Task<IReadOnlyCollection<TariffVariableResponse>> GetVariablesAsync(Guid userId, Guid planId, CancellationToken ct = default)
    {
        var variables = await readDbContext.TariffVariables
            .AsNoTracking()
            .Include(v => v.Rules)
            .Where(v => v.TariffPlanId == planId)
            .OrderBy(v => v.Name)
            .ToListAsync(ct);

        return variables.Select(MapToVariableResponse).ToList();
    }

    private static void ValidateTariffPlanInput(string? currency, DateTimeOffset? validFrom, DateTimeOffset? validTo)
    {
        if (!CurrencyCodes.IsValid(currency))
        {
            throw new ArgumentException(
                "Currency must be a 3-letter ISO 4217 code (e.g. 'PLN', 'EUR', 'USD').", nameof(currency));
        }

        if (validFrom.HasValue && validTo.HasValue && validFrom.Value >= validTo.Value)
        {
            throw new ArgumentException("ValidFrom must be earlier than ValidTo.", nameof(validFrom));
        }
    }

    private void ValidateExpression(string? expression, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        var result = formulaEngine.Parse(expression);
        if (!result.IsValid)
        {
            throw new FormulaValidationException(
                $"{fieldName} is not a valid formula: {string.Join("; ", result.Errors)}");
        }
    }

    public async Task<TariffPlanResponse> CreatePlanAsync(Guid userId, CreateTariffPlanRequest request, CancellationToken ct = default)
    {
        ValidateTariffPlanInput(request.Currency, request.ValidFrom, request.ValidTo);

        var plan = new TariffPlan(
            Guid.NewGuid(),
            request.Name,
            UtilityEnum.Parse<Domain.Entities.UtilityType>(request.UtilityType, nameof(request.UtilityType)),
            request.Currency,
            request.ValidFrom,
            request.ValidTo,
            request.BillingPeriodStartDay,
            UtilityEnum.Parse<Domain.Entities.TariffMode>(request.Mode, nameof(request.Mode)),
            clock.UtcNow);

        dbContext.TariffPlans.Add(plan);
        await dbContext.SaveChangesAsync(ct);

        return MapToResponse(plan);
    }

    public async Task<TariffPlanResponse> UpdatePlanAsync(Guid userId, Guid planId, UpdateTariffPlanRequest request, CancellationToken ct = default)
    {
        var plan = await dbContext.TariffPlans
            .Include(p => p.Variables)
            .ThenInclude(v => v.Rules)
            .Include(p => p.Components)
            .Include(p => p.Formula)
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        ValidateTariffPlanInput(request.Currency, request.ValidFrom, request.ValidTo);

        plan.Update(
            request.Name,
            UtilityEnum.Parse<Domain.Entities.UtilityType>(request.UtilityType, nameof(request.UtilityType)),
            request.Currency,
            request.ValidFrom,
            request.ValidTo,
            request.BillingPeriodStartDay,
            UtilityEnum.Parse<Domain.Entities.TariffMode>(request.Mode, nameof(request.Mode)),
            clock.UtcNow);

        await dbContext.SaveChangesAsync(ct);

        return MapToResponse(plan);
    }

    public async Task DeletePlanAsync(Guid userId, Guid planId, CancellationToken ct = default)
    {
        var plan = await dbContext.TariffPlans
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        dbContext.TariffPlans.Remove(plan);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<TariffPlanResponse> DuplicatePlanAsync(Guid userId, Guid planId, CancellationToken ct = default)
    {
        var sourcePlan = await dbContext.TariffPlans
            .Include(p => p.Variables)
            .ThenInclude(v => v.Rules)
            .Include(p => p.Components)
            .Include(p => p.Formula)
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        var now = clock.UtcNow;
        var newPlan = new TariffPlan(
            Guid.NewGuid(),
            $"{sourcePlan.Name} (Copy)",
            sourcePlan.UtilityType,
            sourcePlan.Currency,
            sourcePlan.ValidFrom,
            sourcePlan.ValidTo,
            sourcePlan.BillingPeriodStartDay,
            sourcePlan.Mode,
            now);

        dbContext.TariffPlans.Add(newPlan);

        foreach (var sourceVar in sourcePlan.Variables)
        {
            var newVar = new TariffVariable(
                Guid.NewGuid(),
                newPlan.Id,
                sourceVar.Name,
                sourceVar.Kind,
                sourceVar.Unit,
                sourceVar.ConstantValue,
                sourceVar.MappingConfigJson);

            newPlan.AddVariable(newVar);
            dbContext.TariffVariables.Add(newVar);

            foreach (var sourceRule in sourceVar.Rules)
            {
                var newRule = new ScheduledCoefficientRule(
                    Guid.NewGuid(),
                    newVar.Id,
                    sourceRule.Priority,
                    sourceRule.DaysOfWeek,
                    sourceRule.StartTime,
                    sourceRule.EndTime,
                    sourceRule.Value,
                    sourceRule.ValidFrom,
                    sourceRule.ValidTo);

                newVar.AddRule(newRule);
                dbContext.ScheduledCoefficientRules.Add(newRule);
            }
        }

        foreach (var sourceComp in sourcePlan.Components)
        {
            var newComp = new TariffComponent(
                Guid.NewGuid(),
                newPlan.Id,
                sourceComp.Name,
                sourceComp.ComponentType,
                sourceComp.UsageVariableName,
                sourceComp.RateVariableName,
                sourceComp.FixedValue,
                sourceComp.Unit);

            newPlan.AddComponent(newComp);
            dbContext.TariffComponents.Add(newComp);
        }

        if (sourcePlan.Formula != null)
        {
            var newFormula = new TariffFormula(
                Guid.NewGuid(),
                newPlan.Id,
                sourcePlan.Formula.VariableCostExpression,
                sourcePlan.Formula.FixedCostExpression);

            newPlan.SetFormula(newFormula);
            dbContext.TariffFormulas.Add(newFormula);
        }

        await dbContext.SaveChangesAsync(ct);

        return MapToResponse(newPlan);
    }

    public async Task<TariffVariableResponse> UpsertVariableAsync(Guid userId, Guid planId, Guid? variableId, UpsertTariffVariableRequest request, CancellationToken ct = default)
    {
        var plan = await dbContext.TariffPlans
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        TariffVariable variable;
        if (variableId.HasValue)
        {
            variable = await dbContext.TariffVariables
                .FirstOrDefaultAsync(v => v.Id == variableId.Value && v.TariffPlanId == planId, ct)
                ?? throw new TariffVariableNotFoundException(variableId.Value);

            variable.Update(
                request.Name,
                UtilityEnum.Parse<TariffVariableKind>(request.Kind, nameof(request.Kind)),
                request.Unit,
                request.ConstantValue,
                request.MappingConfigJson);
        }
        else
        {
            variable = new TariffVariable(
                Guid.NewGuid(),
                planId,
                request.Name,
                UtilityEnum.Parse<TariffVariableKind>(request.Kind, nameof(request.Kind)),
                request.Unit,
                request.ConstantValue,
                request.MappingConfigJson);

            dbContext.TariffVariables.Add(variable);
        }

        await dbContext.SaveChangesAsync(ct);

        await dbContext.Entry(variable).Collection(v => v.Rules).LoadAsync(ct);

        return MapToVariableResponse(variable);
    }

    public async Task DeleteVariableAsync(Guid userId, Guid planId, Guid variableId, CancellationToken ct = default)
    {
        var variable = await dbContext.TariffVariables
            .FirstOrDefaultAsync(v => v.Id == variableId && v.TariffPlanId == planId, ct)
            ?? throw new TariffVariableNotFoundException(variableId);

        dbContext.TariffVariables.Remove(variable);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<TariffFormulaResponse> UpsertFormulaAsync(Guid userId, Guid planId, UpsertTariffFormulaRequest request, CancellationToken ct = default)
    {
        var plan = await dbContext.TariffPlans
            .Include(p => p.Formula)
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        ValidateExpression(request.VariableCostExpression, nameof(request.VariableCostExpression));
        ValidateExpression(request.FixedCostExpression, nameof(request.FixedCostExpression));

        if (plan.Formula != null)
        {
            plan.Formula.Update(request.VariableCostExpression, request.FixedCostExpression);
        }
        else
        {
            var formula = new TariffFormula(
                Guid.NewGuid(),
                planId,
                request.VariableCostExpression,
                request.FixedCostExpression);

            dbContext.TariffFormulas.Add(formula);
        }

        await dbContext.SaveChangesAsync(ct);

        return new TariffFormulaResponse(
            plan.Formula!.Id,
            planId,
            plan.Formula.VariableCostExpression,
            plan.Formula.FixedCostExpression);
    }

    public async Task<TariffFormulaResponse> GetFormulaAsync(Guid userId, Guid planId, CancellationToken ct = default)
    {
        var formula = await readDbContext.TariffFormulas
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.TariffPlanId == planId, ct)
            ?? throw new TariffFormulaNotFoundException(planId);

        return new TariffFormulaResponse(
            formula.Id,
            formula.TariffPlanId,
            formula.VariableCostExpression,
            formula.FixedCostExpression);
    }

    public async Task<TariffComponentResponse> UpsertComponentAsync(Guid userId, Guid planId, Guid? componentId, UpsertTariffComponentRequest request, CancellationToken ct = default)
    {
        var plan = await dbContext.TariffPlans
            .FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new TariffPlanNotFoundException(planId);

        if (request.FixedValue.HasValue && request.FixedValue.Value < 0)
        {
            throw new ArgumentException("Tariff rate must not be negative.", nameof(request.FixedValue));
        }

        TariffComponent component;
        if (componentId.HasValue)
        {
            component = await dbContext.TariffComponents
                .FirstOrDefaultAsync(c => c.Id == componentId.Value && c.TariffPlanId == planId, ct)
                ?? throw new TariffComponentNotFoundException(componentId.Value);

            component.Update(
                request.Name,
                UtilityEnum.Parse<TariffComponentType>(request.ComponentType, nameof(request.ComponentType)),
                request.UsageVariableName,
                request.RateVariableName,
                request.FixedValue,
                request.Unit);
        }
        else
        {
            component = new TariffComponent(
                Guid.NewGuid(),
                planId,
                request.Name,
                UtilityEnum.Parse<TariffComponentType>(request.ComponentType, nameof(request.ComponentType)),
                request.UsageVariableName,
                request.RateVariableName,
                request.FixedValue,
                request.Unit);

            dbContext.TariffComponents.Add(component);
        }

        await dbContext.SaveChangesAsync(ct);

        return MapToComponentResponse(component);
    }

    public async Task DeleteComponentAsync(Guid userId, Guid planId, Guid componentId, CancellationToken ct = default)
    {
        var component = await dbContext.TariffComponents
            .FirstOrDefaultAsync(c => c.Id == componentId && c.TariffPlanId == planId, ct)
            ?? throw new TariffComponentNotFoundException(componentId);

        dbContext.TariffComponents.Remove(component);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<ScheduledCoefficientRuleResponse> UpsertRuleAsync(Guid userId, Guid planId, Guid variableId, Guid? ruleId, UpsertScheduledCoefficientRuleRequest request, CancellationToken ct = default)
    {
        if (request.Value < 0)
        {
            throw new ArgumentException("Tariff rate value must not be negative.", nameof(request.Value));
        }

        var variable = await dbContext.TariffVariables
            .FirstOrDefaultAsync(v => v.Id == variableId && v.TariffPlanId == planId, ct)
            ?? throw new TariffVariableNotFoundException(variableId);

        ScheduledCoefficientRule rule;
        if (ruleId.HasValue)
        {
            rule = await dbContext.ScheduledCoefficientRules
                .FirstOrDefaultAsync(r => r.Id == ruleId.Value && r.TariffVariableId == variableId, ct)
                ?? throw new ScheduledCoefficientRuleNotFoundException(ruleId.Value);

            rule.Update(
                request.Priority,
                request.DaysOfWeek,
                request.StartTime,
                request.EndTime,
                request.Value,
                request.ValidFrom,
                request.ValidTo);
        }
        else
        {
            rule = new ScheduledCoefficientRule(
                Guid.NewGuid(),
                variableId,
                request.Priority,
                request.DaysOfWeek,
                request.StartTime,
                request.EndTime,
                request.Value,
                request.ValidFrom,
                request.ValidTo);

            dbContext.ScheduledCoefficientRules.Add(rule);
        }

        await dbContext.SaveChangesAsync(ct);

        return MapToRuleResponse(rule);
    }

    public async Task DeleteRuleAsync(Guid userId, Guid planId, Guid variableId, Guid ruleId, CancellationToken ct = default)
    {
        var rule = await dbContext.ScheduledCoefficientRules
            .FirstOrDefaultAsync(r => r.Id == ruleId && r.TariffVariableId == variableId, ct)
            ?? throw new ScheduledCoefficientRuleNotFoundException(ruleId);

        dbContext.ScheduledCoefficientRules.Remove(rule);
        await dbContext.SaveChangesAsync(ct);
    }

    public Task<ValidateFormulaResponse> ValidateFormulaAsync(ValidateFormulaRequest request, CancellationToken ct = default)
    {
        var result = formulaEngine.Parse(request.Expression);
        return Task.FromResult(new ValidateFormulaResponse(
            result.IsValid,
            result.Errors,
            result.DetectedVariables.ToList()));
    }

    public Task<ParseFormulaVariablesResponse> ParseFormulaAsync(string expression, CancellationToken ct = default)
    {
        var variables = formulaEngine.ExtractVariables(expression);
        return Task.FromResult(new ParseFormulaVariablesResponse(variables.ToList()));
    }

    private static TariffPlanResponse MapToResponse(TariffPlan plan) => new(
        plan.Id,
        plan.Name,
        plan.UtilityType.ToString(),
        plan.Currency,
        plan.ValidFrom,
        plan.ValidTo,
        plan.BillingPeriodStartDay,
        plan.Mode.ToString(),
        plan.Variables.Select(MapToVariableResponse).ToList(),
        plan.Formula != null ? new TariffFormulaResponse(plan.Formula.Id, plan.Id, plan.Formula.VariableCostExpression, plan.Formula.FixedCostExpression) : null,
        plan.Components.Select(MapToComponentResponse).ToList(),
        plan.CreatedAtUtc,
        plan.UpdatedAtUtc);

    private static TariffVariableResponse MapToVariableResponse(TariffVariable variable) => new(
        variable.Id,
        variable.TariffPlanId,
        variable.Name,
        variable.Kind.ToString(),
        variable.Unit,
        variable.ConstantValue,
        variable.MappingConfigJson,
        variable.Rules.Select(MapToRuleResponse).ToList());

    private static TariffComponentResponse MapToComponentResponse(TariffComponent component) => new(
        component.Id,
        component.TariffPlanId,
        component.Name,
        component.ComponentType.ToString(),
        component.UsageVariableName,
        component.RateVariableName,
        component.FixedValue,
        component.Unit);

    private static ScheduledCoefficientRuleResponse MapToRuleResponse(ScheduledCoefficientRule rule) => new(
        rule.Id,
        rule.TariffVariableId,
        rule.Priority,
        rule.DaysOfWeek,
        rule.StartTime,
        rule.EndTime,
        rule.Value,
        rule.ValidFrom,
        rule.ValidTo);
}
