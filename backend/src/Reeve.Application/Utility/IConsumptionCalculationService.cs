using Reeve.Domain.Entities;

namespace Reeve.Application.Utility;

public enum UsageQualityFlag
{
    Ok = 0,
    CounterResetDetected = 1,
    SparseSamples = 2,
    MissingSamples = 3,
    PartialEstimate = 4,
    UnsupportedConversion = 5
}

public static class UsageQualityFlagDescriptions
{
    public static string Describe(UsageQualityFlag flag) => flag switch
    {
        UsageQualityFlag.CounterResetDetected =>
            "The source counter reset during this period; the first reading after the reset is counted as use since it.",
        UsageQualityFlag.SparseSamples =>
            "The sensor reported infrequently during this period, so usage is a rough estimate.",
        UsageQualityFlag.MissingSamples =>
            "The sensor reported nothing during this period; usage is shown as 0.",
        UsageQualityFlag.PartialEstimate =>
            "Part of this period had no readings, so usage is estimated rather than measured.",
        UsageQualityFlag.UnsupportedConversion =>
            "Reeve cannot convert this meter's unit, so usage is reported as raw sensor values and cannot be combined with other meters or priced.",
        UsageQualityFlag.Ok => string.Empty,
        _ => flag.ToString(),
    };

    public static IEnumerable<string> DescribeAll(IEnumerable<UsageQualityFlag> flags) =>
        flags.Where(f => f != UsageQualityFlag.Ok)
             .Select(Describe)
             .Where(message => !string.IsNullOrEmpty(message))
             .Distinct();
}

public sealed record SamplePoint(DateTimeOffset RecordedAtUtc, double NumericValue, bool LineToNext = false);

public sealed record UsageResult(
    double RawValue,
    double NormalizedValue,
    string NormalizedUnit,
    IReadOnlyList<UsageQualityFlag> Flags)
{
    public bool Measured { get; init; } = true;
}

public interface IConsumptionCalculationService
{
    Task<UsageResult> CalculateAsync(UtilityMeter meter, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);
    Task<IReadOnlyList<SamplePoint>> GetSamplesAsync(UtilityMeter meter, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>> GetCounterSamplesAsync(
        IReadOnlyCollection<UtilityMeter> counters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);
    UsageResult Calculate(IReadOnlyList<SamplePoint> samples, MeasurementKind measurementKind, string unit);
}
