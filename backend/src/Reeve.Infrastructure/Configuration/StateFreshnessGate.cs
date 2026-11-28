using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Configuration;

internal static class StateFreshnessGate
{
    public static bool IsStale(DeviceStateSnapshot snapshot, ISystemClock? clock, TimeSpan staleTtl, TimeSpan sourceTimeWindow, out TimeSpan age)
    {
        age = TimeSpan.Zero;

        if (clock is null || staleTtl <= TimeSpan.Zero) return false;

        if (snapshot.SourceTimestampUtc is not { } src) return false;

        var notAheadOfCapture = snapshot.CapturedAtUtc + sourceTimeWindow;
        age = clock.UtcNow - (src > notAheadOfCapture ? notAheadOfCapture : src);

        if (age <= TimeSpan.Zero) return false;

        return age > staleTtl;
    }
}
