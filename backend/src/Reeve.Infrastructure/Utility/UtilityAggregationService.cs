using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class UtilityAggregationService(
    ReeveDbContext dbContext,
    IConsumptionCalculationService consumptionService,
    ITariffEvaluationService tariffService,
    UtilityDeviceAccessFilter accessFilter,
    IFeatureConfig<HomeConfig> homeConfig,
    ReeveReadDbContext? readDbContext = null,
    ILogger<UtilityAggregationService>? logger = null,
    TimeProvider? timeProvider = null,
    IOptions<AutomationFreshnessOptions>? freshnessOptions = null) : IUtilityAggregationService
{
    private readonly ReeveDbContext dbContext = readDbContext ?? dbContext;

    private const int MaxBuckets = 100_000;

    public async Task<UtilityAggregationResponse> GetAggregationAsync(Guid userId, UtilityAggregationRequest request, CancellationToken ct = default)
    {
        ValidateRange(request);

        var meters = await LoadMetersAsync(userId, request, ct);

        var tariffPlan = request.TariffPlanId.HasValue
            ? await dbContext.TariffPlans
                .Include(p => p.Variables).ThenInclude(v => v.Rules)
                .Include(p => p.Components)
                .Include(p => p.Formula)
                .FirstOrDefaultAsync(p => p.Id == request.TariffPlanId.Value, ct)
            : null;

        if (request.TariffPlanId.HasValue && tariffPlan is null)
        {
            throw new TariffPlanNotFoundException(request.TariffPlanId.Value);
        }

        var bucketed = !string.IsNullOrEmpty(request.Granularity);
        var readings = ReadingsOf(request.FromUtc, request.ToUtc,
            meter => bucketed || tariffPlan?.UtilityType == meter.UtilityType, ct);

        foreach (var meter in meters)
        {
            await readings.MeasureAsync(meter);
        }

        var home = FollowsHomeRule(request)
            ? await HomeElectricityUse.ResolveAsync(dbContext, accessFilter, userId, meters, readings, narrowedByToken: false, ct)
            : null;
        var everyDevice = home?.Basis == HomeElectricityBasis.AllDevices;
        var population = everyDevice
            ? [.. meters.Where(m => m.UtilityType != Domain.Entities.UtilityType.Electricity), .. home!.Counted]
            : meters;
        var all = home is null ? meters : [.. meters.Union(home.Counted)];

        var meterUsage = readings.Usage;
        var meterSamples = readings.Samples;
        var parents = await CountedMeters.LoadParentsAsync(dbContext, ct);
        var scopes = new ScopeEvaluator(tariffService, tariffPlan, request, meterUsage, meterSamples, parents, home, ct);

        double planFixedCost = 0;
        if (tariffPlan != null && request.IncludeFixedCosts)
        {
            var eligibleMeters = all.Where(m => m.UtilityType == tariffPlan.UtilityType).ToList();
            if (eligibleMeters.Count > 0)
            {
                var fixedResult = await tariffService.EvaluateAsync(tariffPlan, request.FromUtc, request.ToUtc, eligibleMeters, fixedCostOnly: true, ct: ct);
                planFixedCost = CoerceFiniteCost(fixedResult.FixedCost);
            }
        }

        var whole = await scopes.EvaluateAsync(all, followsHome: true);
        var rows = await GroupRowsAsync(request, all, population, everyDevice, scopes, whole.Usage, planFixedCost, tariffPlan?.UtilityType);

        var scopeInfo = home is null
            ? BuildScopeInfo(meters, meterUsage, parents)
            : BuildHomeScopeInfo(population, home, meterUsage, parents);

        var timeSeries = await GetTimeSeriesAsync(whole, all, meterUsage, meterSamples, tariffPlan, request, ct);

        return new UtilityAggregationResponse(
            request.FromUtc,
            request.ToUtc,
            rows,
            scopeInfo,
            timeSeries,
            CoerceFiniteCost(whole.Cost?.VariableCost ?? 0) + planFixedCost);
    }

    public async Task<HomeUseResponse> GetHomeUseAsync(Guid userId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct = default)
    {
        UtilityRequestRange.Validate(fromUtc, toUtc);

        var request = new UtilityAggregationRequest(
            [Reeve.Contracts.UtilityType.Electricity], null, null, null, null, fromUtc, toUtc, string.Empty, UtilityGroupBy.UtilityType, false);
        var meters = await LoadMetersAsync(userId, request, ct);
        var readings = ReadingsOf(fromUtc, toUtc, _ => false, ct);

        var home = await HomeElectricityUse.ResolveAsync(dbContext, accessFilter, userId, meters, readings, narrowedByToken: true, ct);
        var used = home.Counted.Select(m => readings.Usage[m.Id]).Where(usage => usage.Measured).ToList();

        return new HomeUseResponse(
            used.Count == 0 ? null : used.Sum(usage => usage.NormalizedValue),
            home.Basis,
            home.CountedDevices,
            home.SilentMeters,
            home.LoneMeters);
    }

    private MeterReadings ReadingsOf(DateTimeOffset fromUtc, DateTimeOffset toUtc, Func<UtilityMeter, bool> keepsSamples, CancellationToken ct) =>
        new(dbContext, consumptionService, fromUtc, toUtc, (timeProvider ?? TimeProvider.System).GetUtcNow(),
            freshnessOptions?.Value ?? new AutomationFreshnessOptions(), keepsSamples, ct);

    private static bool FollowsHomeRule(UtilityAggregationRequest request) =>
        request is { MeterIds: null or { Count: 0 }, DeviceIds: null or { Count: 0 }, LocationIds: null or { Count: 0 } }
        && (request.UtilityTypes is null or { Count: 0 }
            || request.UtilityTypes.Any(type => UtilityEnum.Parse<Domain.Entities.UtilityType>(type, nameof(request.UtilityTypes)) == Domain.Entities.UtilityType.Electricity));

    private async Task<List<UtilityTimeSeriesPoint>> GetTimeSeriesAsync(
        ScopeResult whole,
        List<UtilityMeter> selected,
        IReadOnlyDictionary<Guid, UsageResult> meterUsage,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>> meterSamples,
        TariffPlan? tariffPlan,
        UtilityAggregationRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.Granularity))
        {
            return new List<UtilityTimeSeriesPoint>();
        }

        var buckets = SplitIntoBuckets(request.FromUtc, request.ToUtc, request.Granularity, HomeZoneCalendar.Of(homeConfig, (ILogger?)logger ?? NullLogger.Instance), tariffPlan);
        var timeSeries = new List<UtilityTimeSeriesPoint>(buckets.Count);

        var counted = whole.Counted;
        bool hasScheduledCoefficients = tariffPlan?.Variables.Any(v => v.Kind == TariffVariableKind.ScheduledCoefficient) == true;
        var pricedSelected = selected.Where(m => m.UtilityType == tariffPlan?.UtilityType).ToList();
        var countedIds = counted.Select(m => m.Id).ToHashSet();
        var pricedCountedUsage = counted
            .Where(m => m.UtilityType == tariffPlan?.UtilityType)
            .Sum(m => meterUsage[m.Id].NormalizedValue);
        var wholeVariableCost = whole.VariableCost;

        var counterBuckets = new Dictionary<Guid, Dictionary<DateTimeOffset, double>>();
        foreach (var meter in counted.Where(m => m.MeasurementKind == Domain.Entities.MeasurementKind.CumulativeCounter))
        {
            counterBuckets[meter.Id] = CounterBucketUse(meterSamples[meter.Id], buckets, request.FromUtc, logger);
        }

        foreach (var bucket in buckets)
        {
            ct.ThrowIfCancellationRequested();
            double bucketUsage = 0;
            double pricedBucketUsage = 0;

            foreach (var meter in counted)
            {
                var normalized = NormalizedBucketUsage(meter, bucket, counterBuckets, meterSamples);

                bucketUsage += normalized;
                if (meter.UtilityType == tariffPlan?.UtilityType)
                {
                    pricedBucketUsage += normalized;
                }
            }

            double bucketCost = 0;
            if (tariffPlan != null && hasScheduledCoefficients && pricedSelected.Count > 0)
            {
                var bucketResult = await tariffService.EvaluateAsync(
                    tariffPlan, bucket.From, bucket.To, pricedSelected, variableCostOnly: true,
                    preFetchedSamples: meterSamples, countedMeterIds: countedIds, ct: ct);
                bucketCost = CoerceFiniteCost(bucketResult.VariableCost);
            }
            else if (tariffPlan != null && pricedCountedUsage > 0)
            {
                bucketCost = wholeVariableCost * (pricedBucketUsage / pricedCountedUsage);
            }

            timeSeries.Add(new UtilityTimeSeriesPoint(bucket.From, bucketUsage, CoerceFiniteCost(bucketCost)));
        }

        return timeSeries;
    }

    private double NormalizedBucketUsage(
        UtilityMeter meter,
        (DateTimeOffset From, DateTimeOffset To) bucket,
        Dictionary<Guid, Dictionary<DateTimeOffset, double>> counterBuckets,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>> meterSamples)
    {
        if (counterBuckets.TryGetValue(meter.Id, out var byBucket))
        {
            byBucket.TryGetValue(bucket.From, out var rawUse);
            return ConsumptionCalculator.NormalizeUnit(meter.Unit, rawUse).NormalizedValue;
        }

        var slice = SampleSlicingHelper.Slice(meterSamples[meter.Id], bucket.From, bucket.To, meter.MeasurementKind);
        return consumptionService.Calculate(slice, meter.MeasurementKind, meter.Unit).NormalizedValue;
    }

    private static Dictionary<DateTimeOffset, double> CounterBucketUse(
        IReadOnlyList<SamplePoint> samples,
        List<(DateTimeOffset From, DateTimeOffset To)> buckets,
        DateTimeOffset windowStart,
        ILogger? log)
    {
        var carryIn = samples.Count > 0 && samples[0].RecordedAtUtc <= windowStart ? samples[0] : null;
        var readings = carryIn is null ? samples : samples.Skip(1);
        var bucketOf = CounterUse.AmongStarts([.. buckets.Select(b => b.From)]);

        return CounterUse.PerBucket(carryIn, readings, bucketOf, log).ToDictionary(b => b.Start, b => b.Use);
    }

    internal static void ValidateRange(UtilityAggregationRequest request)
    {
        UtilityRequestRange.Validate(request.FromUtc, request.ToUtc);

        var bucketCount = EstimateBucketCount(request.FromUtc, request.ToUtc, request.Granularity);
        if (bucketCount > MaxBuckets)
        {
            throw new ArgumentException(
                $"The requested range and granularity would produce {bucketCount:N0} time buckets, " +
                $"which exceeds the maximum of {MaxBuckets:N0}. Narrow the range or use a coarser granularity.");
        }
    }

    internal static long EstimateBucketCount(DateTimeOffset from, DateTimeOffset to, string granularity)
    {
        if (string.IsNullOrEmpty(granularity) || from >= to)
        {
            return 0;
        }

        var span = to - from;
        return granularity switch
        {
            UtilityGranularity.Hour => (long)Math.Ceiling(span.TotalHours),
            UtilityGranularity.Day => (long)Math.Ceiling(span.TotalDays),
            UtilityGranularity.Week => (long)Math.Ceiling(span.TotalDays / 7),
            UtilityGranularity.Month or UtilityGranularity.BillingPeriod
                => ((long)to.Year - from.Year) * 12 + (to.Month - from.Month) + 1,
            _ => 1
        };
    }

    internal static List<(DateTimeOffset From, DateTimeOffset To)> SplitIntoBuckets(
        DateTimeOffset from,
        DateTimeOffset to,
        string granularity,
        TimeZoneInfo homeZone,
        TariffPlan? plan = null)
    {
        var buckets = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var anchor = HomeZoneCalendar.WallClock(from, homeZone);
        var current = from;

        for (var step = 1; current < to; step++)
        {
            var next = granularity switch
            {
                UtilityGranularity.Hour => current.AddHours(1),
                UtilityGranularity.Day => HomeZoneCalendar.AtWallClock(anchor.AddDays(step), homeZone),
                UtilityGranularity.Week => HomeZoneCalendar.AtWallClock(anchor.AddDays(7 * step), homeZone),
                UtilityGranularity.Month => HomeZoneCalendar.AtWallClock(anchor.AddMonths(step), homeZone),
                UtilityGranularity.BillingPeriod when plan != null =>
                    BillingPeriodCalculator.GetCurrentBillingPeriod(plan.BillingPeriodStartDay, current, homeZone).To,
                UtilityGranularity.BillingPeriod => HomeZoneCalendar.AtWallClock(anchor.AddMonths(step), homeZone),
                _ => to
            };

            if (next > to) next = to;
            buckets.Add((current, next));
            current = next;
        }

        return buckets;
    }

    private async Task<List<UtilityMeter>> LoadMetersAsync(Guid userId, UtilityAggregationRequest request, CancellationToken ct)
    {
        var query = dbContext.UtilityMeters
            .Include(m => m.Location)
            .AsQueryable();

        if (request.UtilityTypes != null && request.UtilityTypes.Count > 0)
        {
            var types = request.UtilityTypes.Select(t => UtilityEnum.Parse<Domain.Entities.UtilityType>(t, nameof(request.UtilityTypes))).ToList();
            query = query.Where(m => types.Contains(m.UtilityType));
        }

        if (request.MeterIds != null && request.MeterIds.Count > 0)
        {
            query = query.Where(m => request.MeterIds.Contains(m.Id));
        }
        else
        {
            query = query.Where(m => m.IncludeInCalculations);
        }

        if (request.DeviceIds != null && request.DeviceIds.Count > 0)
        {
            query = query.Where(m => request.DeviceIds.Contains(m.SourceDeviceId));
        }

        if (request.LocationIds != null && request.LocationIds.Count > 0)
        {
            query = query.Where(m => m.LocationId.HasValue && request.LocationIds.Contains(m.LocationId.Value));
        }

        var meters = await query.ToListAsync(ct);

        var allowedDeviceIds = await accessFilter.FilterAccessibleDeviceIdsAsync(
            userId, meters.Select(m => m.SourceDeviceId), ct);

        return meters.Where(m => allowedDeviceIds.Contains(m.SourceDeviceId)).ToList();
    }

    private static async Task<List<UtilityAggregationRow>> GroupRowsAsync(
        UtilityAggregationRequest request,
        List<UtilityMeter> all,
        List<UtilityMeter> population,
        bool everyDevice,
        ScopeEvaluator scopes,
        double totalUsage,
        double planFixedCost,
        Domain.Entities.UtilityType? planUtilityType)
    {
        if (request.GroupBy == UtilityGroupBy.UtilityType)
        {
            return await GroupRowsByUtilityTypeAsync(request, all, population, everyDevice, scopes, totalUsage, planFixedCost, planUtilityType);
        }

        var rows = new List<UtilityAggregationRow>();
        foreach (var rowGroup in population.GroupBy(m => GetGroupKey(m, request.GroupBy)))
        {
            var row = await scopes.EvaluateAsync([.. rowGroup], followsHome: everyDevice);
            var first = rowGroup.First();
            rows.Add(new UtilityAggregationRow(
                rowGroup.Key,
                GetDisplayName(first, request.GroupBy),
                first.UtilityType.ToString(),
                row.Usage,
                row.Unit,
                row.VariableCost,
                0,
                row.VariableCost,
                totalUsage > 0 ? (row.Usage / totalUsage) * 100 : 0,
                row.Warnings));
        }

        rows = rows.OrderByDescending(r => r.Usage).ToList();

        if (request.IncludeFixedCosts && planFixedCost != 0 && rows.Count > 0)
        {
            AllocatePlanFixedCost(rows, planFixedCost, planUtilityType);
        }

        return rows;
    }

    private static async Task<List<UtilityAggregationRow>> GroupRowsByUtilityTypeAsync(
        UtilityAggregationRequest request,
        List<UtilityMeter> all,
        List<UtilityMeter> population,
        bool everyDevice,
        ScopeEvaluator scopes,
        double totalUsage,
        double planFixedCost,
        Domain.Entities.UtilityType? planUtilityType)
    {
        var typeRows = new List<UtilityAggregationRow>();
        foreach (var utilityGroup in all.GroupBy(m => m.UtilityType))
        {
            var group = await scopes.EvaluateAsync([.. utilityGroup], followsHome: true);
            var groupFixedCost = request.IncludeFixedCosts && planUtilityType == utilityGroup.Key ? planFixedCost : 0;

            var rooms = new List<(string Key, string Name, ScopeResult Scope)>();
            foreach (var roomGroup in population.Where(m => m.UtilityType == utilityGroup.Key).GroupBy(m => m.LocationId?.ToString() ?? "unassigned"))
            {
                rooms.Add((roomGroup.Key, roomGroup.First().Location?.Name ?? "Unassigned", await scopes.EvaluateAsync([.. roomGroup], followsHome: everyDevice)));
            }

            var roomsUsage = rooms.Sum(r => r.Scope.Usage);
            var children = rooms
                .Select(room =>
                {
                    var roomFixed = groupFixedCost != 0 && roomsUsage > 0
                        ? groupFixedCost * (room.Scope.Usage / roomsUsage)
                        : 0;
                    return new UtilityAggregationRow(
                        room.Key,
                        room.Name,
                        utilityGroup.Key.ToString(),
                        room.Scope.Usage,
                        room.Scope.Unit,
                        room.Scope.VariableCost,
                        roomFixed,
                        room.Scope.VariableCost + roomFixed,
                        group.Usage > 0 ? (room.Scope.Usage / group.Usage) * 100 : 0,
                        room.Scope.Warnings);
                })
                .OrderByDescending(r => r.Usage)
                .ToList();

            typeRows.Add(new UtilityAggregationRow(
                utilityGroup.Key.ToString(),
                utilityGroup.Key.ToString(),
                utilityGroup.Key.ToString(),
                group.Usage,
                group.Unit,
                group.VariableCost,
                groupFixedCost,
                group.VariableCost + groupFixedCost,
                totalUsage > 0 ? (group.Usage / totalUsage) * 100 : 0,
                group.Warnings,
                children));
        }

        return typeRows.OrderByDescending(r => r.Usage).ToList();
    }

    private static void AllocatePlanFixedCost(List<UtilityAggregationRow> rows, double planFixedCost, Domain.Entities.UtilityType? planUtilityType)
    {
        var planTypeStr = planUtilityType?.ToString();
        var eligibleIndices = planTypeStr != null
            ? Enumerable.Range(0, rows.Count).Where(i => rows[i].UtilityType == planTypeStr).ToList()
            : Enumerable.Range(0, rows.Count).ToList();

        if (eligibleIndices.Count > 0)
        {
            var eligibleUsage = eligibleIndices.Sum(i => rows[i].Usage);
            if (eligibleUsage > 0)
            {
                foreach (var i in eligibleIndices)
                {
                    var row = rows[i];
                    var rowFixed = planFixedCost * (row.Usage / eligibleUsage);
                    rows[i] = row with
                    {
                        EstimatedFixedCost = row.EstimatedFixedCost + rowFixed,
                        EstimatedTotalCost = row.EstimatedTotalCost + rowFixed
                    };
                }
            }
            else
            {
                var splitFixed = planFixedCost / eligibleIndices.Count;
                foreach (var i in eligibleIndices)
                {
                    var row = rows[i];
                    rows[i] = row with
                    {
                        EstimatedFixedCost = row.EstimatedFixedCost + splitFixed,
                        EstimatedTotalCost = row.EstimatedTotalCost + splitFixed
                    };
                }
            }
        }
    }

    private static double CoerceFiniteCost(double cost) => double.IsFinite(cost) ? cost : 0;

    private static string GetGroupKey(UtilityMeter meter, string groupBy)
    {
        return groupBy switch
        {
            UtilityGroupBy.UtilityType => meter.UtilityType.ToString(),
            UtilityGroupBy.Room => meter.LocationId?.ToString() ?? "unassigned",
            UtilityGroupBy.Device => meter.SourceDeviceId.ToString(),
            UtilityGroupBy.Meter => meter.Id.ToString(),
            _ => "total"
        };
    }

    private static string GetDisplayName(UtilityMeter meter, string groupBy)
    {
        return groupBy switch
        {
            UtilityGroupBy.UtilityType => meter.UtilityType.ToString(),
            UtilityGroupBy.Room => meter.Location?.Name ?? "Unassigned",
            UtilityGroupBy.Device => $"Device {meter.SourceDeviceId}",
            UtilityGroupBy.Meter => meter.Name,
            _ => "Total"
        };
    }

    private static UtilityScopeInfo BuildScopeInfo(
        List<UtilityMeter> allMeters,
        IReadOnlyDictionary<Guid, UsageResult> meterUsage,
        IReadOnlyDictionary<Guid, Guid?> parents)
    {
        if (allMeters.Count == 0)
        {
            return new UtilityScopeInfo(UtilityScopeKind.SelectedDevices, null, null, null, null);
        }

        var utilityTypes = allMeters.Select(m => m.UtilityType).Distinct().ToList();

        if (utilityTypes.Count > 1)
        {
            return new UtilityScopeInfo(UtilityScopeKind.MixedPartial, null, null, null, null);
        }

        var utilityType = utilityTypes[0];

        var utilityMeters = allMeters.Where(m => m.UtilityType == utilityType && m.IncludeInCalculations).ToList();
        var hasHierarchy = utilityMeters.Any(m => m.ParentMeterId != null);
        var roots = utilityMeters.Where(m => m.ParentMeterId == null).ToList();

        if (!hasHierarchy || roots.Count != 1)
        {
            return new UtilityScopeInfo(UtilityScopeKind.SelectedDevices, null, null, null, null);
        }

        var mainMeter = roots[0];
        var mainUsage = meterUsage[mainMeter.Id].NormalizedValue;

        var behind = CountedMeters.BehindNearestSelected(allMeters, parents);
        var childrenUsage = UsageBehind(mainMeter.Id, behind, meterUsage);

        return new UtilityScopeInfo(
            UtilityScopeKind.WholeHome,
            mainUsage,
            childrenUsage,
            Math.Max(0, mainUsage - childrenUsage),
            mainUsage > 0 ? Math.Min(100, (childrenUsage / mainUsage) * 100) : null);
    }

    private static UtilityScopeInfo BuildHomeScopeInfo(
        List<UtilityMeter> population,
        HomeElectricityUse.Home home,
        IReadOnlyDictionary<Guid, UsageResult> meterUsage,
        IReadOnlyDictionary<Guid, Guid?> parents)
    {
        var types = population.Select(m => m.UtilityType).Distinct().Count();
        var supplies = home.Supplies.Where(m => meterUsage[m.Id].Measured).ToList();
        var behind = CountedMeters.BehindNearestSelected(population, parents);
        UtilityScopeInfo info;
        if (types > 1)
        {
            info = new UtilityScopeInfo(UtilityScopeKind.MixedPartial, null, null, null, null);
        }
        else if (!supplies.Any(m => behind[m.Id].Any()))
        {
            info = new UtilityScopeInfo(UtilityScopeKind.SelectedDevices, null, null, null, null);
        }
        else
        {
            var onePerDevice = supplies.OrderBy(m => m.CreatedAtUtc).ThenBy(m => m.Id).DistinctBy(m => m.SourceDeviceId);
            var supplyUsage = onePerDevice.Sum(m => meterUsage[m.Id].NormalizedValue);
            var covered = supplies.Sum(m => UsageBehind(m.Id, behind, meterUsage));
            info = new UtilityScopeInfo(
                UtilityScopeKind.WholeHome,
                supplyUsage,
                covered,
                Math.Max(0, supplyUsage - covered),
                supplyUsage > 0 ? Math.Min(100, (covered / supplyUsage) * 100) : null);
        }

        return info with { Basis = home.Basis, SilentMeters = home.SilentMeters };
    }

    private static double UsageBehind(
        Guid meterId,
        ILookup<Guid, UtilityMeter> behind,
        IReadOnlyDictionary<Guid, UsageResult> meterUsage) =>
        behind[meterId].Sum(child => meterUsage[child.Id].Measured
            ? meterUsage[child.Id].NormalizedValue
            : UsageBehind(child.Id, behind, meterUsage));

    private sealed record ScopeResult(List<UtilityMeter> Counted, double Usage, TariffEvaluationResult? Cost, string Unit, List<string> Warnings)
    {
        public double VariableCost => CoerceFiniteCost(Cost?.VariableCost ?? 0);
    }

    private sealed class ScopeEvaluator(
        ITariffEvaluationService tariffService,
        TariffPlan? plan,
        UtilityAggregationRequest request,
        IReadOnlyDictionary<Guid, UsageResult> meterUsage,
        IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>> meterSamples,
        IReadOnlyDictionary<Guid, Guid?> parents,
        HomeElectricityUse.Home? home,
        CancellationToken ct)
    {
        private readonly HashSet<Guid> homeCounted = home?.Counted.Select(m => m.Id).ToHashSet() ?? [];

        private readonly Dictionary<string, ScopeResult> evaluated = [];

        public async Task<ScopeResult> EvaluateAsync(IReadOnlyCollection<UtilityMeter> scope, bool followsHome)
        {
            var ruled = followsHome && home is not null;
            var key = $"{ruled}:{string.Join(',', scope.Select(m => m.Id).Order())}";
            if (evaluated.TryGetValue(key, out var known))
            {
                return known;
            }

            var counted = ruled
                ? [.. CountedMeters.WithoutMetersBehindSelected([.. scope.Where(m => m.UtilityType != Domain.Entities.UtilityType.Electricity)], parents),
                    .. scope.Where(m => homeCounted.Contains(m.Id))]
                : CountedMeters.WithoutMetersBehindSelected(
                    scope,
                    parents,
                    home is null
                        ? null
                        : [.. scope.Where(m => m.UtilityType != Domain.Entities.UtilityType.Electricity || meterUsage[m.Id].Measured)]);
            var priced = scope.Where(m => m.UtilityType == plan?.UtilityType).ToList();
            TariffEvaluationResult? cost = null;
            if (priced.Count > 0)
            {
                cost = await tariffService.EvaluateAsync(
                    plan!, request.FromUtc, request.ToUtc, priced, variableCostOnly: true,
                    preFetchedSamples: meterSamples, countedMeterIds: counted.Select(m => m.Id).ToHashSet(), ct: ct);
            }

            var unitMeter = counted.FirstOrDefault() ?? scope.FirstOrDefault();
            var result = new ScopeResult(
                counted,
                counted.Sum(m => meterUsage[m.Id].NormalizedValue),
                cost,
                unitMeter is null ? string.Empty : meterUsage[unitMeter.Id].NormalizedUnit,
                [.. counted.SelectMany(m => UsageQualityFlagDescriptions.DescribeAll(meterUsage[m.Id].Flags))
                    .Concat(cost?.QualityWarnings ?? [])
                    .Distinct()]);
            evaluated[key] = result;
            return result;
        }
    }
}
