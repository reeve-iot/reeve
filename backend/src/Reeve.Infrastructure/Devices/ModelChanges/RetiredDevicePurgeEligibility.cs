namespace Reeve.Infrastructure.Devices.ModelChanges;

public static class RetiredDevicePurgeEligibility
{
    public static bool CanPurge(bool isRetired, DateTimeOffset? retiredAtUtc, DateTimeOffset cutoff,
        bool hasReferences, bool hasUtilityMeter) =>
        isRetired && retiredAtUtc is { } retiredAt && retiredAt < cutoff && !hasReferences && !hasUtilityMeter;
}
