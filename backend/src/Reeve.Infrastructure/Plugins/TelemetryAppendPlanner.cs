using System.Security.Cryptography;
using System.Text;
using Reeve.Domain.Entities;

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
    IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> Advances);

internal static class TelemetryAppendPlanner
{
    private const int MaxInlineValueLength = 64;

    public static TelemetryAppendPlan Plan(
        IReadOnlyList<TelemetryReading> readings,
        TelemetryLastValues lastValues,
        IReadOnlySet<(Guid LogicalDeviceId, string MetricName)> deltaUsageSeries,
        TimeSpan sourceTimeWindow)
    {
        var latest = lastValues.Read(readings.Select(r => r.Series));
        var rows = new List<PlannedTelemetryRow>(readings.Count);
        var advances = new Dictionary<TelemetrySeriesKey, TelemetryLastValue>();
        foreach (var reading in readings)
        {
            var known = latest.TryGetValue(reading.Series, out var last);
            var recordedAt = TelemetrySampleIdentity.RecordedAt(
                reading.SourceObservedAtUtc, reading.CapturedAtUtc, known ? last.RecordedAtUtc : null, sourceTimeWindow).At;
            var value = Fingerprint(reading);
            var summed = reading.ReportedByMessage && deltaUsageSeries.Contains((reading.LogicalDeviceId, reading.Series.MetricName));
            var isLatest = !known || recordedAt >= last.RecordedAtUtc;
            if (!summed && known && last.Value == value && isLatest)
            {
                continue;
            }

            if (isLatest)
            {
                latest[reading.Series] = advances[reading.Series] = new TelemetryLastValue(value, recordedAt);
            }

            rows.Add(new PlannedTelemetryRow(reading, new TelemetrySample(
                SampleId(reading, recordedAt), reading.LogicalDeviceId, recordedAt, reading.Series.MetricName,
                reading.NumericValue, reading.TextValue, reading.BoolValue, reading.Unit, "normal")));
        }

        return new TelemetryAppendPlan(rows, advances);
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
