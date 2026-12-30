using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility;

internal static class HourlyReadPlan
{
    internal const int MaxRawSamplesPerMeter = 200_000;

    private static readonly TimeSpan Hour = HourlySamplePoints.Hour;

    public static bool MayUseHours(MeasurementKind kind, DateTimeOffset fromUtc, DateTimeOffset toUtc) => kind switch
    {
        MeasurementKind.CumulativeCounter => toUtc - Hour >= HourlySamplePoints.FirstHourAtOrAfter(fromUtc),
        MeasurementKind.DeltaUsage => HourStart(fromUtc) + Hour <= toUtc,
        _ => fromUtc < toUtc
    };

    public static DateTimeOffset FirstRaw(DateTimeOffset fromUtc, DateTimeOffset toUtc, DateTimeOffset? firstRawFromHourStart) =>
        firstRawFromHourStart is not { } first || first >= toUtc ? toUtc
        : first < fromUtc ? fromUtc
        : first;

    public static (DateTimeOffset First, DateTimeOffset Last)? Buckets(
        MeasurementKind kind,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        DateTimeOffset? firstRawFromHourStart,
        long rawReadings)
    {
        var firstRaw = FirstRaw(fromUtc, toUtc, firstRawFromHourStart);
        var aggregatedUntil = rawReadings > MaxRawSamplesPerMeter ? toUtc : firstRaw;
        var firstWholeHour = HourlySamplePoints.FirstHourAtOrAfter(fromUtc);
        var noRawInFirstHour = firstRawFromHourStart is not { } probed || probed >= firstWholeHour;
        var first = kind != MeasurementKind.CumulativeCounter && noRawInFirstHour ? HourStart(fromUtc) : firstWholeHour;
        var noRawInLastHour = firstRawFromHourStart is not { } next || next >= HourStart(toUtc) + Hour;
        var last = kind == MeasurementKind.InstantaneousPower && firstRaw == toUtc && HourStart(toUtc) < toUtc && noRawInLastHour
            ? HourStart(toUtc)
            : HourStart(aggregatedUntil) - Hour;
        return last < first ? null : (first, last);
    }

    public static DateTimeOffset HourStart(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }
}
