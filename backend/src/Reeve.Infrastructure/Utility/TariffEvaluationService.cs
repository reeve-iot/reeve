using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility;

internal sealed class TariffEvaluationService(
    IConsumptionCalculationService consumptionService,
    IFormulaEngine formulaEngine,
    IScheduledCoefficientResolver coefficientResolver,
    IFeatureConfig<HomeConfig> homeConfig,
    ILogger<TariffEvaluationService> logger) : ITariffEvaluationService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private sealed record MeasuredUsageMapping(Guid? MeterId);

    private sealed record MeterScope(IReadOnlyCollection<UtilityMeter> Selected, IReadOnlySet<Guid>? CountedIds)
    {
        public List<UtilityMeter> Counted() =>
            CountedIds is null ? [.. Selected] : [.. Selected.Where(m => CountedIds.Contains(m.Id))];
    }

    public async Task<TariffEvaluationResult> EvaluateAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyCollection<UtilityMeter> meters,
        bool variableCostOnly = false,
        bool fixedCostOnly = false,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null,
        IReadOnlySet<Guid>? countedMeterIds = null,
        CancellationToken ct = default)
    {
        if (variableCostOnly && fixedCostOnly)
            throw new ArgumentException("variableCostOnly and fixedCostOnly are mutually exclusive.");

        var warnings = new List<string>();

        var scope = new MeterScope(meters, countedMeterIds);
        var homeZone = HomeZoneCalendar.Of(homeConfig, logger);

        if (plan.Mode == TariffMode.SimpleComponents)
        {
            return await EvaluateSimpleAsync(plan, fromUtc, toUtc, scope, homeZone, warnings, ct, variableCostOnly, fixedCostOnly, preFetchedSamples);
        }

        return await EvaluateAdvancedAsync(plan, fromUtc, toUtc, scope, homeZone, warnings, ct, variableCostOnly, fixedCostOnly, preFetchedSamples);
    }

    private async Task<TariffEvaluationResult> EvaluateSimpleAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        MeterScope meters,
        TimeZoneInfo homeZone,
        List<string> warnings,
        CancellationToken ct,
        bool variableCostOnly = false,
        bool fixedCostOnly = false,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null)
    {
        double variableCost = 0;
        double fixedCost = 0;

        var needVariableCost = !fixedCostOnly;
        var needFixedCost = !variableCostOnly;

        var variableValues = needVariableCost
            ? await ResolveVariableValuesAsync(plan, fromUtc, toUtc, meters, homeZone, warnings, ct, preFetchedSamples)
            : new Dictionary<string, double>();

        foreach (var component in plan.Components)
        {
            if (needVariableCost)
                variableCost += await VariableComponentCostAsync(plan, component, fromUtc, toUtc, meters, homeZone, variableValues, warnings, ct, preFetchedSamples);
            if (needFixedCost)
                fixedCost += FixedComponentCost(plan, component, fromUtc, toUtc, homeZone);
        }

        return new TariffEvaluationResult(variableCost, fixedCost, variableCost + fixedCost, warnings.Distinct().ToList());
    }

    private async Task<double> VariableComponentCostAsync(
        TariffPlan plan,
        TariffComponent component,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        MeterScope meters,
        TimeZoneInfo homeZone,
        Dictionary<string, double> variableValues,
        List<string> warnings,
        CancellationToken ct,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples)
    {
        switch (component.ComponentType)
        {
            case TariffComponentType.PerUsage:
                return CalculatePerUsage(component, plan, variableValues);
            case TariffComponentType.PerScheduledUsage:
                return await CalculatePerScheduledUsageAsync(plan, component, fromUtc, toUtc, meters, homeZone, variableValues, warnings, ct, preFetchedSamples);
            default:
                return 0;
        }
    }

    private static double FixedComponentCost(
        TariffPlan plan,
        TariffComponent component,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        TimeZoneInfo homeZone) =>
        component.ComponentType switch
        {
            TariffComponentType.FixedPerDay => CalculateFixedPerDay(component, fromUtc, toUtc, homeZone),
            TariffComponentType.FixedPerMonth => CalculateFixedPerMonth(component, fromUtc, toUtc, homeZone),
            TariffComponentType.FixedPerBillingPeriod => BillingPeriodShares(plan, fromUtc, toUtc, homeZone) * (component.FixedValue ?? 0),
            _ => 0
        };

    private async Task<TariffEvaluationResult> EvaluateAdvancedAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        MeterScope meters,
        TimeZoneInfo homeZone,
        List<string> warnings,
        CancellationToken ct,
        bool variableCostOnly = false,
        bool fixedCostOnly = false,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null)
    {
        if (plan.Formula == null)
        {
            return new TariffEvaluationResult(0, 0, 0, ["Tariff plan has no formula configured."]);
        }

        if (fixedCostOnly)
        {
            var fixedOnlyCost = EvaluateFixedFormula(plan, fromUtc, toUtc, homeZone);
            return new TariffEvaluationResult(0, fixedOnlyCost, fixedOnlyCost, warnings.Distinct().ToList());
        }

        var scheduledVariables = plan.Variables.Where(v => v.Kind == TariffVariableKind.ScheduledCoefficient).ToList();

        double variableCost;
        if (scheduledVariables.Count == 0)
        {
            var variableValues = await ResolveVariableValuesAsync(plan, fromUtc, toUtc, meters, homeZone, warnings, ct, preFetchedSamples);
            variableCost = formulaEngine.Evaluate(plan.Formula.VariableCostExpression, variableValues);
        }
        else
        {
            variableCost = await EvaluateVariableCostWithBucketsAsync(plan, fromUtc, toUtc, meters, homeZone, scheduledVariables, warnings, ct, preFetchedSamples);
        }

        if (variableCostOnly)
        {
            return new TariffEvaluationResult(variableCost, 0, variableCost, warnings.Distinct().ToList());
        }

        var fixedCost = EvaluateFixedFormula(plan, fromUtc, toUtc, homeZone);

        return new TariffEvaluationResult(variableCost, fixedCost, variableCost + fixedCost, warnings.Distinct().ToList());
    }

    private double EvaluateFixedFormula(TariffPlan plan, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo homeZone)
    {
        double cost = 0;
        foreach (var slice in BillingPeriodCalculator.Slices(plan.BillingPeriodStartDay, from, to, homeZone))
        {
            cost += slice.Share * formulaEngine.Evaluate(plan.Formula!.FixedCostExpression, WholePeriodConstants(plan, slice, homeZone));
        }

        return cost;
    }

    private static double BillingPeriodShares(TariffPlan plan, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo homeZone) =>
        BillingPeriodCalculator.Slices(plan.BillingPeriodStartDay, from, to, homeZone).Sum(slice => slice.Share);

    private static Dictionary<string, double> WholePeriodConstants(TariffPlan plan, BillingPeriodSlice slice, TimeZoneInfo homeZone)
    {
        var periodDays = HomeZoneCalendar.LocalDays(slice.PeriodFrom, slice.PeriodTo, homeZone);
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in plan.Variables)
        {
            values[variable.Name] = variable.Kind switch
            {
                TariffVariableKind.Constant => variable.ConstantValue ?? 0,
                TariffVariableKind.BillingPeriodValue when variable.Name.ToLowerInvariant() is "days_in_period" or "elapsed_days" => periodDays,
                _ => 0
            };
        }

        return values;
    }

    private sealed record BucketMeterData(
        Dictionary<Guid, IReadOnlyList<SamplePoint>> MeterSamples,
        Dictionary<string, IReadOnlyList<UtilityMeter>> VarToMeters);

    private async Task<double> EvaluateVariableCostWithBucketsAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        MeterScope meters,
        TimeZoneInfo homeZone,
        List<TariffVariable> scheduledVariables,
        List<string> warnings,
        CancellationToken ct,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null)
    {
        var allRules = scheduledVariables.SelectMany(v => v.Rules).ToList();
        var boundaries = coefficientResolver.SplitIntoBuckets(fromUtc, toUtc, allRules, homeZone, ct);

        var meterData = await LoadBucketMeterDataAsync(plan, fromUtc, toUtc, meters, warnings, ct, preFetchedSamples);

        double totalVariableCost = 0;

        var periodValues = BuildPeriodValues(plan, fromUtc, toUtc, homeZone);

        var additivePeriodValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var seededPeriodValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in periodValues)
        {
            if (IsPeriodVariableAdditive(plan.Formula!.VariableCostExpression, plan.Variables, kvp.Key, periodValues))
                additivePeriodValues[kvp.Key] = kvp.Value;
            else
                seededPeriodValues[kvp.Key] = kvp.Value;
        }

        var scheduledRules = scheduledVariables.ToDictionary(sv => sv.Name, sv => sv.Rules.ToList());

        for (int i = 0; i < boundaries.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bucketFrom = boundaries[i];
            var bucketTo = boundaries[i+1];

            totalVariableCost += EvaluateBucketCost(plan, bucketFrom, bucketTo, homeZone, scheduledVariables, scheduledRules, additivePeriodValues, seededPeriodValues, meterData, warnings);
        }

        if (additivePeriodValues.Count > 0)
        {
            var periodOnceValues = new Dictionary<string, double>(additivePeriodValues, StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in seededPeriodValues)
                periodOnceValues[kvp.Key] = kvp.Value;
            foreach (var variable in plan.Variables)
            {
                if (!periodOnceValues.ContainsKey(variable.Name))
                    periodOnceValues[variable.Name] = 0;
            }

            totalVariableCost += formulaEngine.Evaluate(plan.Formula!.VariableCostExpression, periodOnceValues);
        }

        return totalVariableCost;
    }

    private async Task<BucketMeterData> LoadBucketMeterDataAsync(
        TariffPlan plan,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        MeterScope meters,
        List<string> warnings,
        CancellationToken ct,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples)
    {
        var measuredVars = plan.Variables.Where(v => v.Kind == TariffVariableKind.MeasuredUsage).ToList();
        var meterSamples = new Dictionary<Guid, IReadOnlyList<SamplePoint>>();
        var varToMeters = new Dictionary<string, IReadOnlyList<UtilityMeter>>();

        foreach (var v in measuredVars)
        {
            var resolved = ResolveMetersForVariable(v, meters);
            if (resolved.Count == 0)
            {
                warnings.Add(NoMeterResolvedWarning(v.Name));
                continue;
            }

            varToMeters[v.Name] = resolved;
            foreach (var meter in resolved)
            {
                if (!meterSamples.ContainsKey(meter.Id))
                {
                    meterSamples[meter.Id] = await GetSamplesAsync(meter, fromUtc, toUtc, preFetchedSamples, ct);
                }
            }
        }

        return new BucketMeterData(meterSamples, varToMeters);
    }

    private static Dictionary<string, double> BuildPeriodValues(TariffPlan plan, DateTimeOffset fromUtc, DateTimeOffset toUtc, TimeZoneInfo homeZone)
    {
        var periodValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in plan.Variables)
        {
            if (variable.Kind == TariffVariableKind.Constant)
            {
                periodValues[variable.Name] = variable.ConstantValue ?? 0;
            }
            else if (variable.Kind == TariffVariableKind.BillingPeriodValue)
            {
                periodValues[variable.Name] = CalculateBillingPeriodValue(variable.Name, fromUtc, toUtc, plan.BillingPeriodStartDay, homeZone);
            }
        }

        return periodValues;
    }

    private double EvaluateBucketCost(
        TariffPlan plan,
        DateTimeOffset bucketFrom,
        DateTimeOffset bucketTo,
        TimeZoneInfo homeZone,
        List<TariffVariable> scheduledVariables,
        Dictionary<string, List<ScheduledCoefficientRule>> scheduledRules,
        Dictionary<string, double> additivePeriodValues,
        Dictionary<string, double> seededPeriodValues,
        BucketMeterData meterData,
        List<string> warnings)
    {
        var variableValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in additivePeriodValues.Keys)
            variableValues[name] = 0;
        foreach (var kvp in seededPeriodValues)
            variableValues[kvp.Key] = kvp.Value;

        foreach (var variable in plan.Variables)
        {
            if (variable.Kind == TariffVariableKind.Constant ||
                variable.Kind == TariffVariableKind.BillingPeriodValue)
            {
                continue;
            }
            if (variable.Kind == TariffVariableKind.MeasuredUsage)
            {
                variableValues[variable.Name] = MeasuredBucketUsage(variable, bucketFrom, bucketTo, meterData, warnings);
            }
            else if (!variableValues.ContainsKey(variable.Name))
            {
                variableValues[variable.Name] = 0;
            }
        }

        var midpoint = bucketFrom.AddTicks((bucketTo - bucketFrom).Ticks / 2);
        foreach (var sv in scheduledVariables)
        {
            var resolution = coefficientResolver.Resolve(sv, scheduledRules[sv.Name], midpoint, homeZone);
            variableValues[sv.Name] = resolution.Value;
            foreach (var w in resolution.Warnings) warnings.Add(w);
        }

        return formulaEngine.Evaluate(plan.Formula!.VariableCostExpression, variableValues);
    }

    private double MeasuredBucketUsage(
        TariffVariable variable,
        DateTimeOffset bucketFrom,
        DateTimeOffset bucketTo,
        BucketMeterData meterData,
        List<string> warnings)
    {
        double bucketUsage = 0;
        if (meterData.VarToMeters.TryGetValue(variable.Name, out var resolvedMeters))
        {
            foreach (var meter in resolvedMeters)
            {
                if (!meterData.MeterSamples.TryGetValue(meter.Id, out var samples)) continue;

                var bucketSamples = SampleSlicingHelper.Slice(samples, bucketFrom, bucketTo, meter.MeasurementKind);
                var result = consumptionService.Calculate(bucketSamples, meter.MeasurementKind, meter.Unit);
                bucketUsage += result.NormalizedValue;
                AddQualityWarnings(meter, result.Flags, warnings);
            }
        }

        return bucketUsage;
    }

    private static void AddQualityWarnings(UtilityMeter meter, IEnumerable<UsageQualityFlag> flags, List<string> warnings)
    {
        foreach (var flag in flags)
        {
            if (flag != UsageQualityFlag.Ok)
                warnings.Add($"Meter '{meter.Name}': {UsageQualityFlagDescriptions.Describe(flag)}");
        }
    }

    private bool IsPeriodVariableAdditive(
        string expression,
        IReadOnlyCollection<TariffVariable> variables,
        string periodVariableName,
        IReadOnlyDictionary<string, double> periodValues)
    {
        var periodVariableValue = periodValues[periodVariableName];

        if (periodVariableValue == 0.0)
            return false;

        const double u1 = 1.0;
        const double u2 = 2.0;
        const double u3 = 4.0;
        const double probeTolerance = 1e-9;

        try
        {
            var deltaU1 = ProbeMarginal(expression, variables, periodVariableName, periodVariableValue, periodValues, u1);
            var deltaU2 = ProbeMarginal(expression, variables, periodVariableName, periodVariableValue, periodValues, u2);
            var deltaU3 = ProbeMarginal(expression, variables, periodVariableName, periodVariableValue, periodValues, u3);

            if (double.IsNaN(deltaU1) || double.IsNaN(deltaU2) || double.IsNaN(deltaU3) ||
                double.IsInfinity(deltaU1) || double.IsInfinity(deltaU2) || double.IsInfinity(deltaU3))
            {
                return false;
            }

            var scale = Math.Max(Math.Abs(deltaU1), Math.Max(Math.Abs(deltaU2), Math.Abs(deltaU3)));
            var epsilon = probeTolerance + probeTolerance * scale;
            return Math.Abs(deltaU1 - deltaU2) <= epsilon &&
                   Math.Abs(deltaU1 - deltaU3) <= epsilon;
        }
        catch (FormulaEvaluationException)
        {
            return false;
        }
    }

    private double ProbeMarginal(
        string expression,
        IReadOnlyCollection<TariffVariable> variables,
        string periodVariableName,
        double periodVariableValue,
        IReadOnlyDictionary<string, double> periodValues,
        double usageValue)
    {
        var atV = ProbeEvaluate(expression, variables, periodVariableName, periodVariableValue, periodValues, usageValue);
        var atV0 = ProbeEvaluate(expression, variables, periodVariableName, 0.0, periodValues, usageValue);
        return atV - atV0;
    }

    private double ProbeEvaluate(
        string expression,
        IReadOnlyCollection<TariffVariable> variables,
        string periodVariableName,
        double probeValue,
        IReadOnlyDictionary<string, double> periodValues,
        double usageValue)
    {
        var probeValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables)
        {
            if (string.Equals(variable.Name, periodVariableName, StringComparison.OrdinalIgnoreCase))
                probeValues[variable.Name] = probeValue;
            else if (variable.Kind is TariffVariableKind.Constant or TariffVariableKind.BillingPeriodValue)
                probeValues[variable.Name] = periodValues.TryGetValue(variable.Name, out var real) ? real : 0.0;
            else
                probeValues[variable.Name] = usageValue;
        }

        return formulaEngine.Evaluate(expression, probeValues);
    }

    private async Task<Dictionary<string, double>> ResolveVariableValuesAsync(
        TariffPlan plan,
        DateTimeOffset from,
        DateTimeOffset to,
        MeterScope meters,
        TimeZoneInfo homeZone,
        List<string> warnings,
        CancellationToken ct,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var meterUsageCache = new Dictionary<Guid, UsageResult>();

        foreach (var variable in plan.Variables)
        {
            switch (variable.Kind)
            {
                case TariffVariableKind.Constant:
                    values[variable.Name] = variable.ConstantValue ?? 0;
                    break;
                case TariffVariableKind.MeasuredUsage:
                    values[variable.Name] = await ResolveMeasuredUsageAsync(variable, meters, from, to, preFetchedSamples, meterUsageCache, warnings, ct);
                    break;
                case TariffVariableKind.BillingPeriodValue:
                    values[variable.Name] = CalculateBillingPeriodValue(variable.Name, from, to, plan.BillingPeriodStartDay, homeZone);
                    break;
                case TariffVariableKind.ScheduledCoefficient:
                    values[variable.Name] = variable.ConstantValue ?? 0;
                    break;
                default:
                    values[variable.Name] = 0;
                    break;
            }
        }

        return values;
    }

    private async Task<double> ResolveMeasuredUsageAsync(
        TariffVariable variable,
        MeterScope meters,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples,
        Dictionary<Guid, UsageResult> meterUsageCache,
        List<string> warnings,
        CancellationToken ct)
    {
        var resolved = ResolveMetersForVariable(variable, meters);
        if (resolved.Count == 0)
        {
            warnings.Add(NoMeterResolvedWarning(variable.Name));
            return 0;
        }

        double usage = 0;
        foreach (var meter in resolved)
        {
            if (!meterUsageCache.TryGetValue(meter.Id, out var result))
            {
                var samples = await GetSamplesAsync(meter, from, to, preFetchedSamples, ct);
                result = consumptionService.Calculate(samples, meter.MeasurementKind, meter.Unit);
                meterUsageCache[meter.Id] = result;
                AddQualityWarnings(meter, result.Flags, warnings);
            }
            usage += result.NormalizedValue;
        }
        return usage;
    }

    private static double CalculatePerUsage(
        TariffComponent component,
        TariffPlan plan,
        Dictionary<string, double> variableValues)
    {
        if (component.UsageVariableName == null || plan.Variables.All(v => v.Name != component.UsageVariableName)) return 0;

        variableValues.TryGetValue(component.UsageVariableName, out var usage);

        double rate;
        if (component.RateVariableName != null && variableValues.TryGetValue(component.RateVariableName, out var rateValue))
        {
            rate = rateValue;
        }
        else
        {
            rate = component.FixedValue ?? 0;
        }

        return usage * rate;
    }

    private async Task<double> CalculatePerScheduledUsageAsync(
        TariffPlan plan,
        TariffComponent component,
        DateTimeOffset from,
        DateTimeOffset to,
        MeterScope meters,
        TimeZoneInfo homeZone,
        Dictionary<string, double> variableValues,
        List<string> warnings,
        CancellationToken ct,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples = null)
    {
        var usageVar = plan.Variables.FirstOrDefault(v => v.Name == component.UsageVariableName);
        var rateVar = plan.Variables.FirstOrDefault(v => v.Name == component.RateVariableName);

        if (usageVar == null || usageVar.Kind != TariffVariableKind.MeasuredUsage) return 0;
        if (rateVar == null || rateVar.Kind != TariffVariableKind.ScheduledCoefficient)
        {
            return CalculatePerUsage(component, plan, variableValues);
        }

        var resolved = ResolveMetersForVariable(usageVar, meters);
        if (resolved.Count == 0)
        {
            warnings.Add(NoMeterResolvedWarning(usageVar.Name));
            return 0;
        }

        var boundaries = coefficientResolver.SplitIntoBuckets(from, to, rateVar.Rules.ToList(), homeZone, ct);
        double totalCost = 0;

        foreach (var meter in resolved)
        {
            var samples = await GetSamplesAsync(meter, from, to, preFetchedSamples, ct);
            totalCost = AccumulateScheduledMeterCost(totalCost, meter, samples, boundaries, rateVar, homeZone, warnings, ct);
        }

        return totalCost;
    }

    private double AccumulateScheduledMeterCost(
        double totalCost,
        UtilityMeter meter,
        IReadOnlyList<SamplePoint> samples,
        IReadOnlyList<DateTimeOffset> boundaries,
        TariffVariable rateVar,
        TimeZoneInfo homeZone,
        List<string> warnings,
        CancellationToken ct)
    {
        for (int i = 0; i < boundaries.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bFrom = boundaries[i];
            var bTo = boundaries[i+1];

            var bucketSamples = SampleSlicingHelper.Slice(samples, bFrom, bTo, meter.MeasurementKind);
            var usageResult = consumptionService.Calculate(bucketSamples, meter.MeasurementKind, meter.Unit);
            var midpoint = bFrom.AddTicks((bTo - bFrom).Ticks / 2);
            var rateResolution = coefficientResolver.Resolve(rateVar, rateVar.Rules.ToList(), midpoint, homeZone);

            totalCost += usageResult.NormalizedValue * rateResolution.Value;
            foreach (var w in rateResolution.Warnings) warnings.Add(w);
            AddQualityWarnings(meter, usageResult.Flags, warnings);
        }

        return totalCost;
    }

    private async Task<IReadOnlyList<SamplePoint>> GetSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>? preFetchedSamples,
        CancellationToken ct)
    {
        if (preFetchedSamples != null && preFetchedSamples.TryGetValue(meter.Id, out var cached))
        {
            return SampleSlicingHelper.Slice(cached, from, to, meter.MeasurementKind);
        }
        return await consumptionService.GetSamplesAsync(meter, from, to, ct);
    }

    private static double CalculateFixedPerDay(TariffComponent component, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo homeZone)
    {
        var days = HomeZoneCalendar.LocalDays(from, to, homeZone);
        return days * (component.FixedValue ?? 0);
    }

    private static double CalculateFixedPerMonth(TariffComponent component, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo homeZone)
    {
        double totalMonths = 0;
        var current = from;
        while (current < to)
        {
            var local = HomeZoneCalendar.WallClock(current, homeZone);
            var monthStart = new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
            var nextMonth = HomeZoneCalendar.AtWallClock(monthStart.AddMonths(1), homeZone);
            var endOfThisMonthRange = nextMonth < to ? nextMonth : to;

            var monthLength = (nextMonth - HomeZoneCalendar.AtWallClock(monthStart, homeZone)).TotalDays;
            totalMonths += (endOfThisMonthRange - current).TotalDays / monthLength;

            current = endOfThisMonthRange;
        }

        return totalMonths * (component.FixedValue ?? 0);
    }

    private static double CalculateBillingPeriodValue(string name, DateTimeOffset from, DateTimeOffset to, int startDay, TimeZoneInfo homeZone)
    {
        return name.ToLowerInvariant() switch
        {
            "days_in_period" => HomeZoneCalendar.LocalDays(from, to, homeZone),
            "elapsed_days" => CalculateElapsedDays(to, startDay, homeZone),
            _ => 0
        };
    }

    private static double CalculateElapsedDays(DateTimeOffset to, int startDay, TimeZoneInfo homeZone)
    {
        var (periodFrom, _) = BillingPeriodCalculator.GetCurrentBillingPeriod(startDay, to, homeZone);
        return HomeZoneCalendar.LocalDays(periodFrom, to, homeZone);
    }

    private List<UtilityMeter> ResolveMetersForVariable(TariffVariable variable, MeterScope meters)
    {
        if (string.IsNullOrWhiteSpace(variable.MappingConfigJson)) return meters.Counted();

        var mapped = ReadMappedMeter(variable, meters.Selected);
        return mapped != null ? [mapped] : [];
    }

    private static string NoMeterResolvedWarning(string variableName) =>
        $"No meter resolved for variable '{variableName}'. Using 0.";

    private UtilityMeter? ReadMappedMeter(TariffVariable variable, IReadOnlyCollection<UtilityMeter> meters)
    {
        try
        {
            var mapping = JsonSerializer.Deserialize<MeasuredUsageMapping>(variable.MappingConfigJson!, JsonOptions);
            if (mapping?.MeterId != null)
            {
                return meters.FirstOrDefault(m => m.Id == mapping.MeterId);
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to parse mapping config for variable {VariableName}", variable.Name);
        }

        return null;
    }
}
