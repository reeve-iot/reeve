namespace Reeve.Application.Utility;

public enum UsageQualityFlag
{
    Ok = 0,
    CounterResetDetected = 1,
    MissingSamples = 3,
    PartialEstimate = 4,
    UnsupportedConversion = 5,
    HistoryPending = 6
}

public static class UsageQualityFlagDescriptions
{
    public static string Describe(UsageQualityFlag flag) => flag switch
    {
        UsageQualityFlag.CounterResetDetected =>
            "The source counter reset during this period; the first reading after the reset is counted as use since it.",
        UsageQualityFlag.MissingSamples =>
            "The sensor reported nothing during this period; usage is shown as 0.",
        UsageQualityFlag.PartialEstimate =>
            "Part of this period is older than the readings Reeve keeps, so its usage is an estimate.",
        UsageQualityFlag.UnsupportedConversion =>
            "Reeve cannot convert this meter's unit, so usage is reported as raw sensor values and cannot be combined with other meters or priced.",
        UsageQualityFlag.HistoryPending =>
            "Reeve is still adding up this meter's history; the figures appear in a few minutes.",
        UsageQualityFlag.Ok => string.Empty,
        _ => flag.ToString(),
    };

    public static IEnumerable<string> DescribeAll(IEnumerable<UsageQualityFlag> flags) =>
        flags.Where(f => f != UsageQualityFlag.Ok)
             .Select(Describe)
             .Where(message => !string.IsNullOrEmpty(message))
             .Distinct();
}

public sealed record UsageResult(
    double NormalizedValue,
    string NormalizedUnit,
    IReadOnlyList<UsageQualityFlag> Flags)
{
    public bool Measured { get; init; } = true;

    public bool HistoryPending => Flags.Contains(UsageQualityFlag.HistoryPending);
}
