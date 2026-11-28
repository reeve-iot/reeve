using CmdScale.EntityFrameworkCore.TimescaleDB.Query;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Analytics;

public sealed class DeviceTelemetryHourlyQueries(
    ReeveDbContext dbContext,
    ReeveReadDbContext? readDbContext = null)
{
    private readonly ReeveDbContext dbContext = readDbContext ?? dbContext;

    public async Task<IReadOnlyList<DeviceTelemetryHourlyRow>> GetHourlyAggregatesAsync(
        Guid logicalDeviceId,
        string metricName,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metricName);

        return await dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.LogicalDeviceId == logicalDeviceId
                          && row.MetricName == metricName
                          && row.Bucket >= start
                          && row.Bucket <= end)
            .OrderBy(row => row.Bucket)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceTelemetryHourlyRow>> GetLastAtOrBeforeAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset bucketAtOrBefore,
        CancellationToken cancellationToken = default)
    {
        if (series.Count == 0)
            return Array.Empty<DeviceTelemetryHourlyRow>();

        var probes = series.Select(s => LastAtOrBeforeProbe(s.LogicalDeviceId, s.MetricName, bucketAtOrBefore));
        return await probes.Aggregate((all, next) => all.Concat(next)).ToListAsync(cancellationToken);
    }

    private IQueryable<DeviceTelemetryHourlyRow> LastAtOrBeforeProbe(Guid logicalDeviceId, string metricName, DateTimeOffset bucketAtOrBefore) =>
        dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.LogicalDeviceId == logicalDeviceId && row.MetricName == metricName && row.Bucket <= bucketAtOrBefore)
            .OrderByDescending(row => row.Bucket)
            .Take(1);

    public async Task<IReadOnlyList<DeviceTelemetryHourlyRow>> GetHourlyAggregatesAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        if (series.Count == 0)
            return Array.Empty<DeviceTelemetryHourlyRow>();

        var predicate = SeriesPredicate.AnyOf<DeviceTelemetryHourlyRow>(series, pair =>
            row => row.LogicalDeviceId == pair.LogicalDeviceId && row.MetricName == pair.MetricName);

        return await dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.Bucket >= start && row.Bucket <= end)
            .Where(predicate)
            .OrderBy(row => row.LogicalDeviceId)
            .ThenBy(row => row.MetricName)
            .ThenBy(row => row.Bucket)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HourlySeriesTotals>> GetHourlyTotalsAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        if (series.Count == 0)
            return Array.Empty<HourlySeriesTotals>();

        var predicate = SeriesPredicate.AnyOf<DeviceTelemetryHourlyRow>(series, pair =>
            row => row.LogicalDeviceId == pair.LogicalDeviceId && row.MetricName == pair.MetricName);

        return await dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.Bucket >= start && row.Bucket <= end)
            .Where(predicate)
            .GroupBy(row => new { row.LogicalDeviceId, row.MetricName })
            .Select(group => new HourlySeriesTotals(
                group.Key.LogicalDeviceId,
                group.Key.MetricName,
                group.Sum(row => row.Count),
                group.Sum(row => row.Sum ?? 0.0),
                group.Min(row => row.Min),
                group.Max(row => row.Max),
                group.Max(row => row.Unit)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HourlyAverage>> GetRebucketedAveragesAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset start,
        DateTimeOffset end,
        TimeSpan interval,
        CancellationToken cancellationToken = default)
    {
        if (series.Count == 0)
            return Array.Empty<HourlyAverage>();

        return await RebucketedAverages(series, start, end, interval).ToListAsync(cancellationToken);
    }

    private IQueryable<HourlyAverage> RebucketedAverages(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset start,
        DateTimeOffset end,
        TimeSpan interval)
    {
        var predicate = SeriesPredicate.AnyOf<DeviceTelemetryHourlyRow>(series, pair =>
            row => row.LogicalDeviceId == pair.LogicalDeviceId && row.MetricName == pair.MetricName);

        return dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.Bucket >= start && row.Bucket <= end)
            .Where(predicate)
            .GroupBy(row => new { row.LogicalDeviceId, row.MetricName, Slot = EF.Functions.TimeBucket(EF.Constant(interval), row.Bucket) })
            .OrderBy(group => group.Key.LogicalDeviceId)
            .ThenBy(group => group.Key.MetricName)
            .ThenBy(group => group.Key.Slot)
            .Select(group => new HourlyAverage(
                group.Key.LogicalDeviceId,
                group.Key.MetricName,
                group.Key.Slot,
                group.Sum(row => row.Sum ?? 0.0) / Math.Max(1L, group.Sum(row => row.Count)),
                group.Max(row => row.Unit)));
    }

    public async Task<IReadOnlyList<HourlyAverage>> GetHourlyAveragesAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        if (series.Count == 0)
            return Array.Empty<HourlyAverage>();

        var predicate = SeriesPredicate.AnyOf<DeviceTelemetryHourlyRow>(series, pair =>
            row => row.LogicalDeviceId == pair.LogicalDeviceId && row.MetricName == pair.MetricName);

        return await dbContext.Set<DeviceTelemetryHourlyRow>()
            .Where(row => row.Bucket >= start && row.Bucket <= end)
            .Where(predicate)
            .OrderBy(row => row.LogicalDeviceId)
            .ThenBy(row => row.MetricName)
            .ThenBy(row => row.Bucket)
            .Select(row => new HourlyAverage(row.LogicalDeviceId, row.MetricName, row.Bucket, row.Avg, row.Unit))
            .ToListAsync(cancellationToken);
    }
}

public sealed record HourlySeriesTotals(
    Guid LogicalDeviceId, string MetricName, long Count, double Sum, double? Min, double? Max, string? Unit);

public sealed record HourlyAverage(Guid LogicalDeviceId, string MetricName, DateTimeOffset Bucket, double? Avg, string? Unit);
