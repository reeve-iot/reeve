using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class UtilityPreviewService(
    ReeveDbContext dbContext,
    ITariffEvaluationService tariffEvaluationService,
    IConsumptionCalculationService consumptionService,
    IFormulaEngine formulaEngine,
    UtilityDeviceAccessFilter accessFilter,
    ReeveReadDbContext? readDbContext = null) : IUtilityPreviewService
{
    private readonly ReeveDbContext dbContext = readDbContext ?? dbContext;

    public Task<ManualFormulaPreviewResponse> ManualPreviewAsync(Guid userId, ManualFormulaPreviewRequest request, CancellationToken ct = default)
    {
        try
        {
            var variableValues = new Dictionary<string, double>(request.VariableValues, StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in request.ScheduledValues)
            {
                if (kvp.Value.Count > 0)
                {
                    variableValues[kvp.Key] = kvp.Value.Sum(v => v.Usage);
                }
            }

            double variableCost = formulaEngine.Evaluate(request.VariableCostExpression, variableValues);
            double fixedCost = formulaEngine.Evaluate(request.FixedCostExpression, variableValues);

            if (!double.IsFinite(variableCost) || !double.IsFinite(fixedCost))
            {
                return Task.FromResult(new ManualFormulaPreviewResponse(
                    0, 0, 0,
                    "Formula produced a non-finite result (e.g. division by zero or numeric overflow)."));
            }

            return Task.FromResult(new ManualFormulaPreviewResponse(
                variableCost,
                fixedCost,
                variableCost + fixedCost,
                null));
        }
        catch (Exception ex) when (ex is FormulaParseException or FormulaEvaluationException or MissingVariableMappingException)
        {
            return Task.FromResult(new ManualFormulaPreviewResponse(0, 0, 0, ex.Message));
        }
    }

    public async Task<HistoricalSensorPreviewResponse> HistoricalPreviewAsync(Guid userId, HistoricalSensorPreviewRequest request, CancellationToken ct = default)
    {
        UtilityRequestRange.Validate(request.FromUtc, request.ToUtc);

        var plan = await dbContext.TariffPlans
            .Include(p => p.Variables)
            .ThenInclude(v => v.Rules)
            .Include(p => p.Formula)
            .Include(p => p.Components)
            .FirstOrDefaultAsync(p => p.Id == request.TariffPlanId, ct);

        if (plan == null)
        {
            throw new TariffPlanNotFoundException(request.TariffPlanId);
        }

        var query = MetersMatching(request, plan);

        var loadedMeters = await query.ToListAsync(ct);

        var allowedDeviceIds = await accessFilter.FilterAccessibleDeviceIdsAsync(
            userId, loadedMeters.Select(m => m.SourceDeviceId), ct);
        var selectedMeters = loadedMeters.Where(m => allowedDeviceIds.Contains(m.SourceDeviceId)).ToList();
        var meterSamples = new Dictionary<Guid, IReadOnlyList<SamplePoint>>();
        var meterUsage = new Dictionary<Guid, UsageResult>();

        async Task<UsageResult> MeasureAsync(UtilityMeter meter)
        {
            if (meterUsage.TryGetValue(meter.Id, out var known))
            {
                return known;
            }

            var samples = await consumptionService.GetSamplesAsync(meter, request.FromUtc, request.ToUtc, ct);
            meterSamples[meter.Id] = samples;
            return meterUsage[meter.Id] = consumptionService.Calculate(samples, meter.MeasurementKind, meter.Unit);
        }

        var home = plan.UtilityType == Domain.Entities.UtilityType.Electricity
                   && request is { MeterId: null, DeviceId: null, LocationId: null }
            ? await HomeElectricityUse.ResolveAsync(dbContext, accessFilter, userId, selectedMeters, MeasureAsync, ct)
            : null;
        IReadOnlyList<UtilityMeter> countedMeters = home?.Counted
            ?? (request.MeterId.HasValue
                ? selectedMeters
                : CountedMeters.WithoutMetersBehindSelected(selectedMeters, await CountedMeters.LoadParentsAsync(dbContext, ct)));

        double totalUsage = 0;
        string? unit = null;
        bool mixedUnits = false;
        var warnings = new List<string>();

        foreach (var meter in countedMeters)
        {
            var usageResult = await MeasureAsync(meter);
            totalUsage += usageResult.NormalizedValue;
            warnings.AddRange(UsageQualityFlagDescriptions.DescribeAll(usageResult.Flags));
            if (unit == null)
            {
                unit = usageResult.NormalizedUnit;
            }
            else if (!string.Equals(unit, usageResult.NormalizedUnit, StringComparison.OrdinalIgnoreCase))
            {
                mixedUnits = true;
            }
        }

        if (countedMeters.Count == 0)
        {
            warnings.Add($"No {plan.UtilityType.ToString().ToLowerInvariant()} meter in the selection counts in calculations, so the usage is 0.");
        }

        if (mixedUnits)
        {
            warnings.Add("Selected meters report different units; total usage is summed in mixed units.");
        }

        var result = await tariffEvaluationService.EvaluateAsync(
            plan, request.FromUtc, request.ToUtc, [.. selectedMeters.Union(countedMeters)],
            preFetchedSamples: meterSamples, countedMeterIds: countedMeters.Select(m => m.Id).ToHashSet(), ct: ct);
        warnings.AddRange(result.QualityWarnings);

        if (!double.IsFinite(totalUsage))
        {
            warnings.Add("Usage calculation produced a non-finite result (e.g. numeric overflow); usage shown as 0.");
            totalUsage = 0;
        }

        double estimatedCost = result.TotalCost;
        if (!double.IsFinite(estimatedCost))
        {
            warnings.Add("Tariff formula produced a non-finite result (e.g. division by zero or numeric overflow); cost shown as 0.");
            estimatedCost = 0;
        }

        bool hasRootMeter = countedMeters.Any(m => m.ParentMeterId == null);
        double coverage = countedMeters.Count > 0 && (request.WholeHome || hasRootMeter) ? 100 : 0;

        return new HistoricalSensorPreviewResponse(
            totalUsage,
            unit,
            estimatedCost,
            new HistoricalPreviewDataQuality(
                warnings.Distinct().ToList(),
                coverage))
        {
            Basis = home?.Basis,
            SilentMeters = home?.SilentMeters,
        };
    }

    private IQueryable<UtilityMeter> MetersMatching(HistoricalSensorPreviewRequest request, TariffPlan plan)
    {
        var query = dbContext.UtilityMeters.AsQueryable();

        if (request.MeterId.HasValue)
        {
            query = query.Where(m => m.Id == request.MeterId.Value);
        }
        else
        {
            query = query.Where(m => m.IncludeInCalculations && m.UtilityType == plan.UtilityType);
            if (request.DeviceId.HasValue)
            {
                query = query.Where(m => m.SourceDeviceId == request.DeviceId.Value);
            }
            else if (request.LocationId.HasValue)
            {
                query = query.Where(m => m.LocationId == request.LocationId.Value);
            }
        }

        return query;
    }
}
