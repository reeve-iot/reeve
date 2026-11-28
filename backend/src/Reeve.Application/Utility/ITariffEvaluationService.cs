using Reeve.Domain.Entities;

namespace Reeve.Application.Utility;

public sealed record TariffEvaluationResult(
    double VariableCost,
    double FixedCost,
    double TotalCost,
    IReadOnlyCollection<string> QualityWarnings);

public interface ITariffEvaluationService
{
    Task<TariffEvaluationResult> EvaluateAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyCollection<UtilityMeter> meters,
        CancellationToken ct = default,
        bool variableCostOnly = false,
        bool fixedCostOnly = false,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null,
        IReadOnlySet<Guid>? countedMeterIds = null);
}
