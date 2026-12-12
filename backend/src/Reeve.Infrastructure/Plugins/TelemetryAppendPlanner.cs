using System.Security.Cryptography;
using System.Text;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Plugins;

internal enum TelemetryValueKind
{
    Number,
    Text,
    Bool,
}

internal sealed record TelemetryReading(
    TelemetrySeriesKey Series,
    Guid LogicalDeviceId,
    TelemetryValueKind Kind,
    string ComparableValue,
    double? NumericValue,
    string? TextValue,
    bool? BoolValue,
    string? Unit,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? SourceObservedAtUtc,
    bool ReportedByMessage = false);

internal readonly record struct PlannedTelemetryRow(TelemetryReading Reading, TelemetrySample Sample);

internal sealed record TelemetryAppendPlan(
    IReadOnlyList<PlannedTelemetryRow> Rows,
    IReadOnlyCollection<TelemetryAdvance> Advances,
    IReadOnlyCollection<TelemetryCopyKey> Claims,
    DateTimeOffset ClaimedAtUtc = default)
{
    public static readonly TelemetryAppendPlan Empty = new([], [], []);
}

internal static class TelemetryAppendPlanner
{
    private const int MaxInlineValueLength = 64;

    public static async Task<TelemetryAppendPlan> PlanAsync(
        IReadOnlyList<TelemetryReading> readings,
        ITelemetryLastValueStore store,
        TelemetryStreamPredecessors predecessors,
        IReadOnlySet<(Guid LogicalDeviceId, string MetricName)> deltaUsageSeries,
        TelemetryIngestOptions options,
        CancellationToken cancellationToken)
    {
        if (readings.Count == 0)
        {
            return TelemetryAppendPlan.Empty;
        }

        var stored = await store.ReadAsync(readings.Select(r => r.Series).Distinct().ToArray(), cancellationToken);

        var latest = new Dictionary<TelemetrySeriesKey, TelemetryLastValue>(stored);
        var accepted = new List<(TelemetryReading Reading, TelemetryRecordedTime Time, string Value, TelemetryCopyKey? Copy)>(readings.Count);
        var touched = new Dictionary<TelemetrySeriesKey, TelemetryAdvance>();
        AcceptReadings(readings, store, predecessors, deltaUsageSeries, options, stored, latest, accepted, touched);

        var copies = accepted.Where(a => a.Copy is not null).Select(a => a.Copy!.Value).ToHashSet();
        var granted = copies.Count == 0
            ? new HashSet<TelemetryCopyKey>()
            : new HashSet<TelemetryCopyKey>(await store.ClaimAsync(copies, options.CopyClaimCommitWindow, cancellationToken));
        var claims = granted.ToArray();

        var rows = new List<PlannedTelemetryRow>(accepted.Count);
        var advances = new Dictionary<TelemetrySeriesKey, TelemetryAdvance>();
        PlanRows(accepted, granted, stored, rows, advances);

        foreach (var (series, touch) in touched)
        {
            advances.TryAdd(series, touch);
        }

        var claimedAt = accepted.Where(a => a.Copy is not null).Select(a => a.Reading.CapturedAtUtc).DefaultIfEmpty().Max();
        return new TelemetryAppendPlan(rows, advances.Values, claims, claimedAt);
    }

    private static void AcceptReadings(
        IReadOnlyList<TelemetryReading> readings,
        ITelemetryLastValueStore store,
        TelemetryStreamPredecessors predecessors,
        IReadOnlySet<(Guid LogicalDeviceId, string MetricName)> deltaUsageSeries,
        TelemetryIngestOptions options,
        IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> stored,
        Dictionary<TelemetrySeriesKey, TelemetryLastValue> latest,
        List<(TelemetryReading Reading, TelemetryRecordedTime Time, string Value, TelemetryCopyKey? Copy)> accepted,
        Dictionary<TelemetrySeriesKey, TelemetryAdvance> touched)
    {
        foreach (var reading in readings)
        {
            var known = latest.TryGetValue(reading.Series, out var last);
            var time = TelemetrySampleIdentity.RecordedAt(
                reading.SourceObservedAtUtc, reading.CapturedAtUtc, known ? last.RecordedAtUtc : null, options.SourceTimeWindow);
            var value = Fingerprint(reading);
            var summed = reading.ReportedByMessage && deltaUsageSeries.Contains((reading.LogicalDeviceId, reading.Series.MetricName));

            var copy = CopyKeyFor(reading, time, value, store, predecessors, stored);

            if (!summed && known && last.Value == value && time.At >= last.RecordedAtUtc)
            {
                if (store.RecordRefreshAge is { } refreshAge && time.At - last.WrittenAtUtc >= refreshAge)
                {
                    touched[reading.Series] = new TelemetryAdvance(reading.Series, last with { RefreshedAtUtc = time.At }, last);
                }

                continue;
            }

            if (!known || time.At >= last.RecordedAtUtc)
            {
                latest[reading.Series] = new TelemetryLastValue(value, time.At);
            }

            accepted.Add((reading, time, value, copy));
        }
    }

    private static TelemetryCopyKey? CopyKeyFor(
        TelemetryReading reading,
        TelemetryRecordedTime time,
        string value,
        ITelemetryLastValueStore store,
        TelemetryStreamPredecessors predecessors,
        IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> stored)
    {
        if (!store.ClaimsCopies || time.FromSource)
        {
            return null;
        }

        return new TelemetryCopyKey(
            reading.Series,
            predecessors.Advance(reading.Series, value, stored.TryGetValue(reading.Series, out var clusterLast) ? clusterLast.Value : null),
            value);
    }

    private static void PlanRows(
        List<(TelemetryReading Reading, TelemetryRecordedTime Time, string Value, TelemetryCopyKey? Copy)> accepted,
        HashSet<TelemetryCopyKey> granted,
        IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> stored,
        List<PlannedTelemetryRow> rows,
        Dictionary<TelemetrySeriesKey, TelemetryAdvance> advances)
    {
        foreach (var (reading, time, value, copy) in accepted)
        {
            if (copy is { } key && !granted.Contains(key))
            {
                continue;
            }

            rows.Add(new PlannedTelemetryRow(reading, new TelemetrySample(
                SampleId(reading, time.At), reading.LogicalDeviceId, time.At, reading.Series.MetricName,
                reading.NumericValue, reading.TextValue, reading.BoolValue, reading.Unit, "normal")));

            TelemetryLastValue? expected = stored.TryGetValue(reading.Series, out var before) ? before : null;
            var newest = advances.TryGetValue(reading.Series, out var pending) ? pending.Next.RecordedAtUtc : expected?.RecordedAtUtc;
            if (newest is null || time.At >= newest)
            {
                advances[reading.Series] = new TelemetryAdvance(reading.Series, new TelemetryLastValue(value, time.At), expected);
            }
        }
    }

    public static async Task CommitAsync(
        TelemetryAppendPlan plan, ITelemetryLastValueStore store, TelemetryIngestOptions options, Func<Task> commit)
    {
        try
        {
            await commit();
        }
        catch
        {
            if (plan.Claims.Count > 0)
            {
                await store.ReleaseAsync(plan.Claims, CancellationToken.None);
            }

            throw;
        }

        if (plan.Claims.Count > 0)
        {
            await store.SettleAsync(plan.Claims, plan.ClaimedAtUtc + options.CopyDedupWindow, CancellationToken.None);
        }

        await store.AdvanceAsync(plan.Advances, CancellationToken.None);
    }

    private static Guid SampleId(TelemetryReading reading, DateTimeOffset recordedAt) => reading switch
    {
        { Kind: TelemetryValueKind.Number, NumericValue: { } number } =>
            TelemetrySampleIdentity.ForNumber(reading.Series.DeviceSourceId, reading.Series.MetricName, recordedAt, number),
        { Kind: TelemetryValueKind.Bool, BoolValue: { } flag } =>
            TelemetrySampleIdentity.ForBool(reading.Series.DeviceSourceId, reading.Series.MetricName, recordedAt, flag),
        _ => TelemetrySampleIdentity.ForText(reading.Series.DeviceSourceId, reading.Series.MetricName, recordedAt, reading.ComparableValue),
    };

    private static string Fingerprint(TelemetryReading reading)
    {
        var tag = reading.Kind switch
        {
            TelemetryValueKind.Number => "n:",
            TelemetryValueKind.Bool => "b:",
            _ => "t:",
        };
        var value = tag + reading.ComparableValue;
        return value.Length <= MaxInlineValueLength
            ? value
            : "#" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
