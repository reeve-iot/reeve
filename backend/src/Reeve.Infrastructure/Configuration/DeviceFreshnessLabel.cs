using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Configuration;

internal static class DeviceFreshnessLabel
{
    public static readonly TimeSpan NoSilenceWindow = TimeSpan.Zero;

    private static readonly HashSet<string> PresenceDeviceTypes =
        new(Enum.GetNames<DeviceKind>(), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> BatteryCadenceDeviceTypes =
        new(StringComparer.OrdinalIgnoreCase) { "sensor" };

    public static TimeSpan ResolveTtl(string? deviceType, AutomationFreshnessOptions options, int? overrideSeconds)
    {
        if (overrideSeconds is > 0)
        {
            return TimeSpan.FromSeconds(overrideSeconds.Value);
        }

        if (deviceType is null)
        {
            return NoSilenceWindow;
        }

        if (PresenceDeviceTypes.Contains(deviceType))
        {
            return options.PresenceLabelTtl;
        }

        return BatteryCadenceDeviceTypes.Contains(deviceType) ? options.SensorLabelTtl : NoSilenceWindow;
    }

    public static bool IsSilent(
        string? deviceType,
        int? overrideSeconds,
        DateTimeOffset? observedAtUtc,
        DateTimeOffset now,
        AutomationFreshnessOptions options)
    {
        if (deviceType is null || observedAtUtc is null)
        {
            return false;
        }

        return CanBeSilent(deviceType, overrideSeconds) && now - observedAtUtc.Value > options.SilentAfter;
    }

    public static bool CanBeSilent(string deviceType, int? overrideSeconds) =>
        PresenceDeviceTypes.Contains(deviceType)
        || BatteryCadenceDeviceTypes.Contains(deviceType)
        || (overrideSeconds is > 0 && SafetySensorTypes.Contains(deviceType));

    public static string Compute(
        DeviceAvailability availability,
        DateTimeOffset? observedAtUtc,
        DateTimeOffset now,
        TimeSpan labelTtl)
    {
        if (availability == DeviceAvailability.Offline)
        {
            return "offline";
        }

        if (observedAtUtc is null)
        {
            return "unknown";
        }

        if (labelTtl <= TimeSpan.Zero)
        {
            return "fresh";
        }

        var age = now - observedAtUtc.Value;
        return age <= labelTtl ? "fresh" : "stale";
    }

    public static string Compute(
        DeviceAvailability availability,
        DateTimeOffset? observedAtUtc,
        DateTimeOffset now,
        TimeSpan labelTtl,
        bool sourceSessionLost)
        => sourceSessionLost && availability != DeviceAvailability.Offline
            ? "stale"
            : Compute(availability, observedAtUtc, now, labelTtl);
}
