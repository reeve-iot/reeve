using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Utility;

internal sealed record TariffEvaluationResult(
    double VariableCost,
    double FixedCost,
    double TotalCost,
    IReadOnlyCollection<string> QualityWarnings);

internal interface ITariffEvaluationService
{
    TariffEvaluationResult Evaluate(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyCollection<UtilityMeter> meters,
        IReadOnlyDictionary<Guid, MeterUse> use,
        bool variableCostOnly = false,
        bool fixedCostOnly = false,
        IReadOnlySet<Guid>? countedMeterIds = null,
        CancellationToken ct = default);
}
