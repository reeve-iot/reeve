using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Configuration;

internal static class StateFreshnessGate
{
    public static bool IsStale(DeviceStateSnapshot snapshot, ISystemClock? clock, TimeSpan staleTtl, TimeSpan sourceTimeWindow, out TimeSpan age) =>
        IsStale(snapshot.SourceTimestampUtc, snapshot.CapturedAtUtc, clock, staleTtl, sourceTimeWindow, out age);

    public static bool IsStale(
        DateTimeOffset? sourceTimestampUtc, DateTimeOffset capturedAtUtc, ISystemClock? clock, TimeSpan staleTtl, TimeSpan sourceTimeWindow,
        out TimeSpan age)
    {
        age = TimeSpan.Zero;

        if (clock is null || staleTtl <= TimeSpan.Zero) return false;

        if (sourceTimestampUtc is not { } src) return false;

        var notAheadOfCapture = capturedAtUtc + sourceTimeWindow;
        age = clock.UtcNow - (src > notAheadOfCapture ? notAheadOfCapture : src);

        if (age <= TimeSpan.Zero) return false;

        return age > staleTtl;
    }
}
