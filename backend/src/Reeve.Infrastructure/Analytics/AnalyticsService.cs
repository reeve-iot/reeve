using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB.Query;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Analytics;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Telemetry;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Analytics;

public sealed class AnalyticsService(
    ReeveDbContext dbContext,
    DeviceAccessContextProvider accessContexts,
    IAnalyticsSourceSelector sourceSelector,
    DeviceTelemetryHourlyQueries hourlyQueries,
    AnalyticsMetrics analyticsMetrics,
    ReeveReadDbContext? readDbContext = null,
    IAuthorizationService? authorizationService = null,
    ICurrentUserAccessor? currentUserAccessor = null,
    ILogger<AnalyticsService>? logger = null) : IAnalyticsService
{
    private const string OneHourBucket = "1 hour";

    private readonly ReeveDbContext readDbContext = readDbContext ?? dbContext;
    private readonly CounterReadingFeed counterFeed = new(readDbContext ?? dbContext);
    private readonly IAuthorizationService? authorizationService = authorizationService;
    private readonly ICurrentUserAccessor? currentUserAccessor = currentUserAccessor;

    private static string SourceLabel(AnalyticsSource source) =>
        source == AnalyticsSource.HourlyAggregate
            ? AnalyticsMetrics.RoutingSourceLabel.Hourly
            : AnalyticsMetrics.RoutingSourceLabel.Raw;


    private static readonly HashSet<string> SupportedMetrics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "min", "max", "avg", "median", "stddev", "count", "sum", "first", "last", "range", "p95", "use"
    };

    private static readonly HashSet<string> ValidBucketIntervals = new HashSet<string>
    {
        "1 minute", "5 minutes", "15 minutes", OneHourBucket, "6 hours", "1 day"
    };

    public async Task<IReadOnlyCollection<NumericDevicePropertyResponse>> GetNumericPropertiesAsync(
        Guid userId, CancellationToken ct = default)
    {
        var accessContext = await accessContexts.GetAsync(userId, ct);

        IQueryable<LogicalDevice> deviceQuery = readDbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Capabilities);

        if (!accessContext.BaseCanView)
        {
            var deviceIdsWithOverrides = accessContext.Overrides.Keys.ToArray();
            deviceQuery = deviceQuery.Where(d => deviceIdsWithOverrides.Contains(d.Id));
        }

        var devices = await deviceQuery
            .OrderBy(d => d.FriendlyName)
            .ToListAsync(ct);

        var scopeAllowed = await ResolvePatScopeAllowedDevicesAsync(
            devices.Select(d => d.Id).Distinct().ToArray(), ct);

        var results = new List<NumericDevicePropertyResponse>();

        foreach (var device in devices)
        {
            if (scopeAllowed is not null && !scopeAllowed.Contains(device.Id)) continue;

            var access = ResolveCanView(accessContext, device.Id);
            if (!access) continue;

            var numericCaps = device.Capabilities
                .Where(c => ChartSeriesSemantics.NumberDescriptor(c.CapabilityKey) is not null)
                .OrderBy(c => c.FriendlyName ?? c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.CapabilityKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var displayNameCounts = numericCaps
                .GroupBy(c => (c.FriendlyName ?? c.DisplayName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var displayNameIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var cap in numericCaps)
            {
                var baseName = cap.FriendlyName ?? cap.DisplayName;
                string finalName;
                if (displayNameCounts.TryGetValue(baseName, out var count) && count > 1)
                {
                    displayNameIndexes.TryGetValue(baseName, out var idx);
                    displayNameIndexes[baseName] = idx + 1;
                    finalName = $"{baseName} {idx + 1}";
                }
                else
                {
                    finalName = baseName;
                }

                results.Add(new NumericDevicePropertyResponse(
                    device.Id,
                    device.FriendlyName,
                    cap.CapabilityKey,
                    finalName,
                    DeclaredUnit(cap.CapabilityKey, cap.Unit))
                {
                    Role = CanonicalCapabilityRoles.ResolveCanonical(cap.CapabilityKey, cap.IsControllable),
                });
            }
        }

        return results;
    }

    public async Task<HistoricalChartResponse> GetChartDataAsync(
        Guid userId, HistoricalChartRequest request, CancellationToken ct = default)
    {
        ValidateDateRange(request.FromUtc, request.ToUtc);

        var accessContext = await accessContexts.GetAsync(userId, ct);
        var bucketInterval = ComputeBucketInterval(request.FromUtc, request.ToUtc);

        if (!ValidBucketIntervals.Contains(bucketInterval))
            throw new InvalidOperationException($"Unexpected bucket interval value: {bucketInterval}");

        var scopeAllowed = await ResolvePatScopeAllowedDevicesAsync(request.Series, ct);
        var accessibleSeries = request.Series
            .Where(s => IsSeriesAccessible(accessContext, scopeAllowed, s))
            .ToArray();

        var capabilityLookup = await BatchFetchCapabilityInfoAsync(accessibleSeries, ct);
        var deviceNameLookup = await BatchFetchDeviceNamesAsync(accessibleSeries, ct);

        if (accessibleSeries.Length == 0)
        {
            return new HistoricalChartResponse(request.FromUtc, request.ToUtc, bucketInterval, []);
        }

        var stepSeries = accessibleSeries
            .Where(s => capabilityLookup.TryGetValue((s.LogicalDeviceId, s.MetricName), out var info) && info.IsControllable)
            .ToArray();
        var stepKeys = stepSeries.Select(s => (s.LogicalDeviceId, s.MetricName)).ToHashSet();
        var measuredSeries = accessibleSeries.Where(s => !stepKeys.Contains((s.LogicalDeviceId, s.MetricName))).ToArray();

        var source = sourceSelector.ChooseSource(request.FromUtc, request.ToUtc);
        analyticsMetrics.RecordRoutingDecision(SourceLabel(source));
        var allPoints = new List<ChartDataPointRaw>();
        if (measuredSeries.Length > 0)
        {
            allPoints.AddRange(await QueryMeasuredChartPointsAsync(source, measuredSeries, request, bucketInterval, ct));
        }

        var carryIns = new Dictionary<(Guid, string), ChartDataPointRaw>();
        if (stepSeries.Length > 0)
        {
            allPoints.AddRange(await QueryChartPointsFromRawAsync(stepSeries, request.FromUtc, request.ToUtc, bucketInterval, lastPerBucket: true, ct));
            await CollectCarryInsAsync(stepSeries, request.FromUtc, carryIns, ct);
        }

        var lastReportByDevice = await BatchFetchLastReportAsync(accessibleSeries, ct);
        var goneSeries = accessibleSeries
            .Where(s => lastReportByDevice.TryGetValue(s.LogicalDeviceId, out var r) && !r.Holds(s.MetricName))
            .ToArray();
        var lastReadingOfGone = new Dictionary<(Guid, string), DateTimeOffset>();
        if (goneSeries.Length > 0)
        {
            await CollectLastReadingsAsync(goneSeries, request.ToUtc, lastReadingOfGone, ct);
        }

        var pointsGrouped = allPoints
            .GroupBy(p => (p.LogicalDeviceId, p.MetricName))
            .ToDictionary(g => g.Key, g => g.ToList());

        var counterSeries = accessibleSeries
            .Where(s => pointsGrouped.TryGetValue((s.LogicalDeviceId, s.MetricName), out var rows)
                        && rows.Any(p => ChartSeriesSemantics.IsCounterUnit(p.Unit)))
            .ToArray();
        var bucketSpan = ParseBucketInterval(bucketInterval);
        var counterUse = await ReadCounterUseAsync(counterSeries, request.FromUtc, request.ToUtc, CounterUse.OnGrid(bucketSpan),
            throughHours: source == AnalyticsSource.HourlyAggregate && bucketSpan.Ticks % TimeSpan.TicksPerHour == 0, ct);

        var seriesResults = new List<ChartSeriesResult>();

        foreach (var series in accessibleSeries)
        {
            seriesResults.Add(BuildChartSeriesResult(
                series, request, capabilityLookup, deviceNameLookup, pointsGrouped, carryIns, stepKeys,
                lastReportByDevice, lastReadingOfGone, counterUse));
        }

        return new HistoricalChartResponse(request.FromUtc, request.ToUtc, bucketInterval, seriesResults);
    }

    private static bool IsSeriesAccessible(UserAccessContext accessContext, IReadOnlySet<Guid>? scopeAllowed, AnalyticsSeriesConfig series) =>
        ResolveCanView(accessContext, series.LogicalDeviceId) && (scopeAllowed is null || scopeAllowed.Contains(series.LogicalDeviceId));

    private async Task<List<ChartDataPointRaw>> QueryMeasuredChartPointsAsync(
        AnalyticsSource source,
        AnalyticsSeriesConfig[] measuredSeries,
        HistoricalChartRequest request,
        string bucketInterval,
        CancellationToken ct) =>
        source == AnalyticsSource.HourlyAggregate
            ? await QueryChartPointsFromHourlyAggregateAsync(measuredSeries, request.FromUtc, request.ToUtc, bucketInterval, ct)
            : await QueryChartPointsFromRawAsync(measuredSeries, request.FromUtc, request.ToUtc, bucketInterval, lastPerBucket: false, ct);

    private async Task CollectCarryInsAsync(
        AnalyticsSeriesConfig[] stepSeries,
        DateTimeOffset fromUtc,
        Dictionary<(Guid, string), ChartDataPointRaw> carryIns,
        CancellationToken ct)
    {
        foreach (var carry in await QueryEdgePointsAsync(stepSeries, fromUtc, ct))
            carryIns[(carry.LogicalDeviceId, carry.MetricName)] = carry;
    }

    private async Task CollectLastReadingsAsync(
        AnalyticsSeriesConfig[] goneSeries,
        DateTimeOffset toUtc,
        Dictionary<(Guid, string), DateTimeOffset> lastReadingOfGone,
        CancellationToken ct)
    {
        foreach (var reading in await QueryEdgePointsAsync(goneSeries, toUtc, ct))
            lastReadingOfGone[(reading.LogicalDeviceId, reading.MetricName)] = reading.Bucket;
    }

    private static ChartSeriesResult BuildChartSeriesResult(
        AnalyticsSeriesConfig series,
        HistoricalChartRequest request,
        Dictionary<(Guid LogicalDeviceId, string MetricName), CapabilityInfo> capabilityLookup,
        Dictionary<Guid, string> deviceNameLookup,
        Dictionary<(Guid LogicalDeviceId, string MetricName), List<ChartDataPointRaw>> pointsGrouped,
        Dictionary<(Guid, string), ChartDataPointRaw> carryIns,
        HashSet<(Guid LogicalDeviceId, string MetricName)> stepKeys,
        Dictionary<Guid, DeviceReport> lastReportByDevice,
        Dictionary<(Guid, string), DateTimeOffset> lastReadingOfGone,
        Dictionary<(Guid, string), CounterUse.Accumulator> counterUse)
    {
        capabilityLookup.TryGetValue((series.LogicalDeviceId, series.MetricName), out var capInfo);
        var displayName = capInfo?.DisplayName;
        deviceNameLookup.TryGetValue(series.LogicalDeviceId, out var deviceFriendlyName);

        pointsGrouped.TryGetValue((series.LogicalDeviceId, series.MetricName), out var points);
        carryIns.TryGetValue((series.LogicalDeviceId, series.MetricName), out var carry);
        var unit = points?.Select(p => p.Unit).FirstOrDefault(u => u is not null) ?? carry?.Unit ?? capInfo?.Unit;
        var isStep = stepKeys.Contains((series.LogicalDeviceId, series.MetricName));

        lastReportByDevice.TryGetValue(series.LogicalDeviceId, out var report);
        DateTimeOffset? lastStored = lastReadingOfGone.TryGetValue((series.LogicalDeviceId, series.MetricName), out var lastReading)
            ? lastReading
            : points is { Count: > 0 } ? points.Max(p => p.Bucket) : carry?.Bucket;
        var heldUntil = ChartSeriesSemantics.HeldUntil(
            unit, report?.LastReportUtc, request.ToUtc, report?.Holds(series.MetricName) ?? true, lastStored);
        var carryIn = isStep && carry is not null
            ? ChartSeriesSemantics.CarryIn(carry.Value, heldUntil, request.FromUtc)
            : null;

        return new ChartSeriesResult(
            series.LogicalDeviceId,
            deviceFriendlyName ?? string.Empty,
            series.MetricName,
            displayName,
            unit,
            points?.Select(p => new ChartDataPoint(p.Bucket, p.Value)).ToArray() ?? [],
            isStep ? ChartInterpolation.Step : ChartInterpolation.Linear,
            carryIn,
            heldUntil)
        {
            Use = counterUse.TryGetValue((series.LogicalDeviceId, series.MetricName), out var use)
                ? use.Buckets().Select(b => new ChartDataPoint(b.Start, b.Use)).ToArray()
                : null
        };
    }

    public async Task<StatisticsResponse> GetStatisticsAsync(
        Guid userId, StatisticsRequest request, CancellationToken ct = default)
    {
        ValidateDateRange(request.FromUtc, request.ToUtc);

        var normalizedMetrics = request.Metrics
            .Where(m => SupportedMetrics.Contains(m))
            .Select(m => m.ToLowerInvariant())
            .Distinct()
            .ToArray();

        if (normalizedMetrics.Length == 0)
        {
            normalizedMetrics = ["min", "max", "avg"];
        }

        var accessContext = await accessContexts.GetAsync(userId, ct);

        var scopeAllowed = await ResolvePatScopeAllowedDevicesAsync(request.Series, ct);
        var accessibleSeries = request.Series
            .Where(s => IsSeriesAccessible(accessContext, scopeAllowed, s))
            .ToArray();

        var capabilityLookup = await BatchFetchCapabilityInfoAsync(accessibleSeries, ct);
        var deviceNameLookup = await BatchFetchDeviceNamesAsync(accessibleSeries, ct);

        if (accessibleSeries.Length == 0)
        {
            return new StatisticsResponse(request.FromUtc, request.ToUtc, normalizedMetrics, []);
        }

        var source = sourceSelector.ChooseSource(request.FromUtc, request.ToUtc);
        analyticsMetrics.RecordRoutingDecision(SourceLabel(source));
        var rawRows = source == AnalyticsSource.HourlyAggregate
            ? await QueryStatisticsFromHourlyAggregateAsync(accessibleSeries, request.FromUtc, request.ToUtc, ct)
            : await QueryStatisticsFromRawAsync(accessibleSeries, request.FromUtc, request.ToUtc, ct);

        var rowsBySeries = rawRows
            .ToDictionary(r => (r.LogicalDeviceId, r.MetricName));

        var counterUse = new Dictionary<(Guid, string), CounterUse.Accumulator>();
        if (normalizedMetrics.Contains("use"))
        {
            var counters = accessibleSeries
                .Where(s => rowsBySeries.TryGetValue((s.LogicalDeviceId, s.MetricName), out var row) && ChartSeriesSemantics.IsCounterUnit(row.Unit))
                .ToArray();
            counterUse = await ReadCounterUseAsync(counters, request.FromUtc, request.ToUtc, _ => default,
                throughHours: source == AnalyticsSource.HourlyAggregate, ct);
        }

        var rows = new List<StatisticsRowResult>();

        foreach (var series in accessibleSeries)
        {
            AddStatisticsRow(rows, series, capabilityLookup, deviceNameLookup, rowsBySeries, counterUse);
        }

        return new StatisticsResponse(request.FromUtc, request.ToUtc, normalizedMetrics, rows);
    }

    private static void AddStatisticsRow(
        List<StatisticsRowResult> rows,
        AnalyticsSeriesConfig series,
        Dictionary<(Guid LogicalDeviceId, string MetricName), CapabilityInfo> capabilityLookup,
        Dictionary<Guid, string> deviceNameLookup,
        Dictionary<(Guid LogicalDeviceId, string MetricName), StatisticsRaw> rowsBySeries,
        Dictionary<(Guid, string), CounterUse.Accumulator> counterUse)
    {
        capabilityLookup.TryGetValue((series.LogicalDeviceId, series.MetricName), out var capInfo);
        var displayName = capInfo?.DisplayName;
        deviceNameLookup.TryGetValue(series.LogicalDeviceId, out var deviceFriendlyName);

        if (rowsBySeries.TryGetValue((series.LogicalDeviceId, series.MetricName), out var raw))
        {
            rows.Add(new StatisticsRowResult(
                series.LogicalDeviceId,
                deviceFriendlyName ?? string.Empty,
                series.MetricName,
                displayName,
                raw.Unit,
                raw.Count,
                raw.Min,
                raw.Max,
                raw.Avg,
                raw.Stddev,
                raw.Median,
                raw.P95,
                raw.Sum,
                raw.First,
                raw.Last,
                raw.Min.HasValue && raw.Max.HasValue ? raw.Max.Value - raw.Min.Value : null)
            {
                Use = counterUse.TryGetValue((series.LogicalDeviceId, series.MetricName), out var use) && use.Measured
                    ? use.Buckets().Sum(b => b.Use)
                    : null
            });
        }
    }

    private Task<List<ChartDataPointRaw>> QueryChartPointsFromRawAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> accessibleSeries,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string bucketInterval,
        bool lastPerBucket,
        CancellationToken ct) =>
        RawChartPoints(accessibleSeries, fromUtc, toUtc, ParseBucketInterval(bucketInterval), lastPerBucket).ToListAsync(ct);

    private IQueryable<ChartDataPointRaw> RawChartPoints(
        IReadOnlyCollection<AnalyticsSeriesConfig> accessibleSeries,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        TimeSpan bucketSpan,
        bool lastPerBucket)
    {
        var series = accessibleSeries.Select(s => (s.LogicalDeviceId, s.MetricName));
        var slots = readDbContext.TelemetrySamples.AsNoTracking()
            .Where(s => s.RecordedAtUtc >= fromUtc && s.RecordedAtUtc < toUtc && s.NumericValue != null)
            .Where(SeriesPredicate.AnyOf<TelemetrySample>(series, pair =>
                s => s.LogicalDeviceId == pair.LogicalDeviceId && s.MetricName == pair.MetricName))
            .GroupBy(s => new { s.LogicalDeviceId, s.MetricName, Slot = EF.Functions.TimeBucket(EF.Constant(bucketSpan), s.RecordedAtUtc) });

        return lastPerBucket
            ? slots
                .OrderBy(g => g.Key.LogicalDeviceId).ThenBy(g => g.Key.MetricName).ThenBy(g => g.Max(s => s.RecordedAtUtc))
                .Select(g => new ChartDataPointRaw
                {
                    LogicalDeviceId = g.Key.LogicalDeviceId,
                    MetricName = g.Key.MetricName,
                    Bucket = g.Max(s => s.RecordedAtUtc),
                    Value = EF.Functions.Last(g.Select(s => ValueTuple.Create(s.NumericValue!.Value, s.RecordedAtUtc))),
                    Unit = g.Max(s => s.Unit)
                })
            : slots
                .OrderBy(g => g.Key.LogicalDeviceId).ThenBy(g => g.Key.MetricName).ThenBy(g => g.Key.Slot)
                .Select(g => new ChartDataPointRaw
                {
                    LogicalDeviceId = g.Key.LogicalDeviceId,
                    MetricName = g.Key.MetricName,
                    Bucket = g.Key.Slot,
                    Value = g.Average(s => s.NumericValue!.Value),
                    Unit = g.Max(s => s.Unit)
                });
    }

    private async Task<Dictionary<(Guid, string), CounterUse.Accumulator>> ReadCounterUseAsync(
        IEnumerable<AnalyticsSeriesConfig> series,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        Func<DateTimeOffset, DateTimeOffset> bucketOf,
        bool throughHours,
        CancellationToken ct)
    {
        var counters = series.Select(s => (s.LogicalDeviceId, s.MetricName)).Distinct().ToArray();
        var result = counters.ToDictionary(s => s, _ => new CounterUse.Accumulator(bucketOf, logger));

        if (throughHours)
        {
            foreach (var reading in await counterFeed.ReadThroughHoursAsync(counters, fromUtc, toUtc, ct))
                AddReading(result[(reading.LogicalDeviceId, reading.MetricName)], reading.Bucket, reading.Value, reading.Unit);
            return result;
        }

        await foreach (var reading in counterFeed.ReadAsync(counters, fromUtc, toUtc, ct))
            AddReading(result[(reading.LogicalDeviceId, reading.MetricName)], reading.Bucket, reading.Value, reading.Unit);

        return result;
    }

    private static void AddReading(CounterUse.Accumulator accumulator, DateTimeOffset at, double value, string? unit)
    {
        if (ChartSeriesSemantics.WattHoursPerUnit(unit) is { } wattHours)
            accumulator.Add(new SamplePoint(at, value * wattHours));
    }

    private async Task<List<ChartDataPointRaw>> QueryEdgePointsAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> series,
        DateTimeOffset boundaryUtc,
        CancellationToken ct)
    {
        var points = await counterFeed.EdgePointsAsync([.. series.Select(s => (s.LogicalDeviceId, s.MetricName))], boundaryUtc, CounterReadingFeed.Edge.LastBefore, ct);
        return [.. points.Select(p => new ChartDataPointRaw
        {
            LogicalDeviceId = p.LogicalDeviceId, MetricName = p.MetricName, Bucket = p.Bucket, Value = p.Value, Unit = p.Unit
        })];
    }

    private async Task<List<ChartDataPointRaw>> QueryChartPointsFromHourlyAggregateAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> accessibleSeries,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string bucketInterval,
        CancellationToken ct)
    {
        var seriesKeys = accessibleSeries.Select(s => (s.LogicalDeviceId, s.MetricName)).ToArray();
        if (string.Equals(bucketInterval, OneHourBucket, StringComparison.OrdinalIgnoreCase))
        {
            var averages = await hourlyQueries.GetHourlyAveragesAsync(seriesKeys, fromUtc, toUtc, ct);
            return [.. averages.Select(r => new ChartDataPointRaw
            {
                LogicalDeviceId = r.LogicalDeviceId,
                MetricName = r.MetricName,
                Bucket = r.Bucket,
                Value = r.Avg ?? 0.0,
                Unit = r.Unit
            })];
        }

        var buckets = await hourlyQueries.GetRebucketedAveragesAsync(seriesKeys, fromUtc, toUtc, ParseBucketInterval(bucketInterval), ct);
        return [.. buckets.Select(r => new ChartDataPointRaw
        {
            LogicalDeviceId = r.LogicalDeviceId,
            MetricName = r.MetricName,
            Bucket = r.Bucket,
            Value = r.Avg ?? 0.0,
            Unit = r.Unit
        })];
    }

    private async Task<List<StatisticsRaw>> QueryStatisticsFromRawAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> accessibleSeries,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var filterClauses = new List<string>();
        var sqlParams = new List<object> { fromUtc, toUtc };

        foreach (var s in accessibleSeries)
        {
            filterClauses.Add($"(logical_device_id = {{{sqlParams.Count}}} AND \"MetricName\" = {{{sqlParams.Count + 1}}})");
            sqlParams.Add(s.LogicalDeviceId);
            sqlParams.Add(s.MetricName);
        }

        var filterSql = string.Join(" OR ", filterClauses);

        var sql = @$"
            SELECT
                logical_device_id AS ""LogicalDeviceId"",
                ""MetricName"",
                COUNT(*) AS ""Count"",
                MIN(""NumericValue"") AS ""Min"",
                MAX(""NumericValue"") AS ""Max"",
                AVG(""NumericValue"") AS ""Avg"",
                STDDEV_SAMP(""NumericValue"") AS ""Stddev"",
                percentile_cont(0.5) WITHIN GROUP (ORDER BY ""NumericValue"") AS ""Median"",
                percentile_cont(0.95) WITHIN GROUP (ORDER BY ""NumericValue"") AS ""P95"",
                SUM(""NumericValue"") AS ""Sum"",
                FIRST(""NumericValue"", ""RecordedAtUtc"") AS ""First"",
                LAST(""NumericValue"", ""RecordedAtUtc"") AS ""Last"",
                MAX(""Unit"") AS ""Unit""
            FROM telemetry.device_telemetry
            WHERE ""RecordedAtUtc"" >= {{0}}
              AND ""RecordedAtUtc"" < {{1}}
              AND ""NumericValue"" IS NOT NULL
              AND ({filterSql})
            GROUP BY logical_device_id, ""MetricName""
        ";

        return await readDbContext.Database
            .SqlQueryRaw<StatisticsRaw>(sql, [.. sqlParams])
            .ToListAsync(ct);
    }

    private async Task<List<StatisticsRaw>> QueryStatisticsFromHourlyAggregateAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> accessibleSeries,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var totals = await hourlyQueries.GetHourlyTotalsAsync(
            [.. accessibleSeries.Select(s => (s.LogicalDeviceId, s.MetricName))],
            fromUtc,
            toUtc,
            ct);

        return [.. totals.Select(t => new StatisticsRaw
        {
            LogicalDeviceId = t.LogicalDeviceId,
            MetricName = t.MetricName,
            Count = t.Count,
            Min = t.Min,
            Max = t.Max,
            Avg = t.Count > 0 ? t.Sum / t.Count : null,
            Stddev = null,
            Median = null,
            P95 = null,
            Sum = t.Sum,
            First = null,
            Last = null,
            Unit = t.Unit
        })];
    }

    private static TimeSpan ParseBucketInterval(string bucketInterval) => bucketInterval switch
    {
        "1 minute" => TimeSpan.FromMinutes(1),
        "5 minutes" => TimeSpan.FromMinutes(5),
        "15 minutes" => TimeSpan.FromMinutes(15),
        OneHourBucket => TimeSpan.FromHours(1),
        "6 hours" => TimeSpan.FromHours(6),
        "1 day" => TimeSpan.FromDays(1),
        _ => throw new InvalidOperationException(
            $"Bucket interval '{bucketInterval}' is not supported.")
    };

    private static bool ResolveCanView(UserAccessContext context, Guid deviceId)
    {
        if (context.Overrides.TryGetValue(deviceId, out var mode))
            return mode != DeviceAccessOverrideMode.Hidden;
        return context.BaseCanView;
    }

    private Task<IReadOnlySet<Guid>?> ResolvePatScopeAllowedDevicesAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> series, CancellationToken ct)
        => ResolvePatScopeAllowedDevicesAsync(series.Select(s => s.LogicalDeviceId).Distinct().ToArray(), ct);

    private async Task<IReadOnlySet<Guid>?> ResolvePatScopeAllowedDevicesAsync(
        IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        var principal = currentUserAccessor?.Principal;
        if (authorizationService is null || principal is null || deviceIds.Count == 0)
        {
            return null;
        }

        return await authorizationService.FilterDevicesWithinPatScopeAsync(principal, deviceIds, ct);
    }

    private async Task<Dictionary<Guid, string>> BatchFetchDeviceNamesAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> series, CancellationToken ct)
    {
        if (series.Count == 0)
            return [];

        var deviceIds = series.Select(s => s.LogicalDeviceId).Distinct().ToArray();

        return await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => deviceIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.FriendlyName, ct);
    }

    private sealed record DeviceReport(DateTimeOffset LastReportUtc, IReadOnlySet<string>? HeldKeys)
    {
        public bool Holds(string key) => HeldKeys is null || HeldKeys.Contains(key);
    }

    private async Task<Dictionary<Guid, DeviceReport>> BatchFetchLastReportAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> series, CancellationToken ct)
    {
        var deviceIds = series.Select(s => (Guid?)s.LogicalDeviceId).Distinct().ToArray();

        var rows = await dbContext.DeviceCurrentStates
            .AsNoTracking()
            .Where(state => deviceIds.Contains(state.DeviceSource.LogicalDeviceId))
            .Select(state => new
            {
                DeviceId = state.DeviceSource.LogicalDeviceId,
                state.LastSeenAtUtc,
                state.TypedStateJson,
                state.CapabilityDescriptorJson,
            })
            .ToListAsync(ct);

        return rows
            .Where(r => r.DeviceId is not null)
            .GroupBy(r => r.DeviceId!.Value)
            .ToDictionary(g => g.Key, g => new DeviceReport(
                g.Max(r => r.LastSeenAtUtc),
                KeysHoldingValue(g.Select(r => (r.TypedStateJson, r.CapabilityDescriptorJson)))));
    }

    private static HashSet<string>? KeysHoldingValue(IEnumerable<(JsonDocument? State, JsonDocument? Descriptor)> sources)
    {
        HashSet<string>? held = null;
        foreach (var (stateJson, descriptorJson) in sources)
        {
            var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);
            if (CanonicalDeviceStateReader.ReadTypedState(stateJson, descriptor) is not { } state) continue;

            held ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, value) in CanonicalDeviceStateMap.Build(state, descriptor))
            {
                if (value is not null) held.Add(key);
            }
        }

        return held;
    }

    private sealed record CapabilityInfo(string? DisplayName, string? Unit, bool IsControllable);

    private async Task<Dictionary<(Guid LogicalDeviceId, string MetricName), CapabilityInfo>> BatchFetchCapabilityInfoAsync(
        IReadOnlyCollection<AnalyticsSeriesConfig> series, CancellationToken ct)
    {
        if (series.Count == 0)
            return [];

        var deviceIds = series.Select(s => s.LogicalDeviceId).Distinct().ToArray();

        var allCapabilities = await dbContext.DeviceCapabilities
            .AsNoTracking()
            .Where(c => deviceIds.Contains(c.LogicalDeviceId))
            .Select(c => new { c.LogicalDeviceId, c.CapabilityKey, c.FriendlyName, c.DisplayName, c.Unit, c.IsControllable })
            .ToListAsync(ct);

        var result = new Dictionary<(Guid, string), CapabilityInfo>();

        foreach (var deviceGroup in allCapabilities.GroupBy(c => c.LogicalDeviceId))
        {
            var numericCaps = deviceGroup
                .Where(c => ChartSeriesSemantics.NumberDescriptor(c.CapabilityKey) is not null)
                .OrderBy(c => c.FriendlyName ?? c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.CapabilityKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var displayNameCounts = numericCaps
                .GroupBy(c => c.FriendlyName ?? c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var displayNameIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var cap in numericCaps)
            {
                var baseName = cap.FriendlyName ?? cap.DisplayName;
                string finalName;
                if (displayNameCounts.TryGetValue(baseName, out var count) && count > 1)
                {
                    displayNameIndexes.TryGetValue(baseName, out var idx);
                    displayNameIndexes[baseName] = idx + 1;
                    finalName = $"{baseName} {idx + 1}";
                }
                else
                {
                    finalName = baseName;
                }

                result[(deviceGroup.Key, cap.CapabilityKey)] = new CapabilityInfo(finalName, DeclaredUnit(cap.CapabilityKey, cap.Unit), cap.IsControllable);
            }
        }

        return result;
    }

    private static string? DeclaredUnit(string capabilityKey, string? instanceUnit) =>
        instanceUnit ?? ChartSeriesSemantics.NumberDescriptor(capabilityKey)?.Unit;

    private static string ComputeBucketInterval(DateTimeOffset from, DateTimeOffset to)
    {
        var span = to - from;
        return span.TotalHours switch
        {
            <= 1 => "1 minute",
            <= 6 => "5 minutes",
            <= 24 => "15 minutes",
            <= 168 => OneHourBucket,
            <= 720 => "6 hours",
            _ => "1 day"
        };
    }

    private static void ValidateDateRange(DateTimeOffset from, DateTimeOffset to)
    {
        if (from >= to) throw new ArgumentException("FromUtc must be before ToUtc.");
        if ((to - from).TotalDays > 366) throw new ArgumentException("Time range cannot exceed 366 days.");
    }

    private sealed class ChartDataPointRaw
    {
        public Guid LogicalDeviceId { get; set; }
        public string MetricName { get; set; } = null!;
        public DateTimeOffset Bucket { get; set; }
        public double Value { get; set; }

        public string? Unit { get; set; }
    }

    private sealed class StatisticsRaw
    {
        public Guid LogicalDeviceId { get; set; }
        public string MetricName { get; set; } = null!;
        public long Count { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public double? Avg { get; set; }
        public double? Stddev { get; set; }
        public double? Median { get; set; }
        public double? P95 { get; set; }
        public double? Sum { get; set; }
        public double? First { get; set; }
        public double? Last { get; set; }

        public string? Unit { get; set; }
    }
}
