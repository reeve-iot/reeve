using Reeve.Contracts;

namespace Reeve.Application.Utility;

public interface ITariffService
{
    Task<IReadOnlyCollection<TariffPlanSummaryResponse>> GetPlansAsync(Guid userId, CancellationToken ct = default);

    Task<TariffPlanResponse> GetPlanAsync(Guid userId, Guid planId, CancellationToken ct = default);
    
    Task<IReadOnlyCollection<TariffVariableResponse>> GetVariablesAsync(Guid userId, Guid planId, CancellationToken ct = default);

    Task<TariffPlanResponse> CreatePlanAsync(Guid userId, CreateTariffPlanRequest request, CancellationToken ct = default);

    Task<TariffPlanResponse> UpdatePlanAsync(Guid userId, Guid planId, UpdateTariffPlanRequest request, CancellationToken ct = default);

    Task DeletePlanAsync(Guid userId, Guid planId, CancellationToken ct = default);

    Task<TariffPlanResponse> DuplicatePlanAsync(Guid userId, Guid planId, CancellationToken ct = default);

    Task<TariffVariableResponse> UpsertVariableAsync(Guid userId, Guid planId, Guid? variableId, UpsertTariffVariableRequest request, CancellationToken ct = default);

    Task DeleteVariableAsync(Guid userId, Guid planId, Guid variableId, CancellationToken ct = default);

    Task<TariffFormulaResponse> UpsertFormulaAsync(Guid userId, Guid planId, UpsertTariffFormulaRequest request, CancellationToken ct = default);

    Task<TariffFormulaResponse> GetFormulaAsync(Guid userId, Guid planId, CancellationToken ct = default);

    Task<TariffComponentResponse> UpsertComponentAsync(Guid userId, Guid planId, Guid? componentId, UpsertTariffComponentRequest request, CancellationToken ct = default);

    Task DeleteComponentAsync(Guid userId, Guid planId, Guid componentId, CancellationToken ct = default);

    Task<ScheduledCoefficientRuleResponse> UpsertRuleAsync(Guid userId, Guid planId, Guid variableId, Guid? ruleId, UpsertScheduledCoefficientRuleRequest request, CancellationToken ct = default);

    Task DeleteRuleAsync(Guid userId, Guid planId, Guid variableId, Guid ruleId, CancellationToken ct = default);

    Task<ValidateFormulaResponse> ValidateFormulaAsync(ValidateFormulaRequest request, CancellationToken ct = default);

    Task<ParseFormulaVariablesResponse> ParseFormulaAsync(string expression, CancellationToken ct = default);
}
