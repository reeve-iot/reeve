using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal static class ClosingTime
{
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan ReportingGrace = TimeSpan.FromDays(2);

    public static DateTimeOffset CloseTo(DateTimeOffset now) => UtcHour.StartOf(now - SettleDelay);

    public static TimeSpan UntilNextRun(DateTimeOffset now) => CloseTo(now) + UtcHour.Length + SettleDelay - now;

    public static DateTimeOffset EndFor(MeasurementKind kind, DateTimeOffset now, DateTimeOffset heldUntil)
    {
        var closeTo = CloseTo(now);
        var waits = kind == MeasurementKind.InstantaneousPower && heldUntil < closeTo && now - heldUntil <= ReportingGrace;
        return waits ? UtcHour.StartOf(heldUntil) : closeTo;
    }
}
