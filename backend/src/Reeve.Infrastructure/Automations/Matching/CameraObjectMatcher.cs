using System.Globalization;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class CameraObjectMatcher : IDeviceEventMatcher
{
    private readonly string? objectClass;
    private readonly string? zone;
    private readonly double? minConfidence;
    private readonly TimeSpan? minimumInterval;

    public CameraObjectMatcher(IReadOnlyDictionary<string, string> config)
    {
        objectClass = CameraMatching.Trimmed(config.GetValueOrDefault("objectClass"));
        zone = CameraMatching.Trimmed(config.GetValueOrDefault("zone"));
        minimumInterval = CameraMatching.MinimumInterval(config);

        var configuredFloor = config.GetValueOrDefault("minConfidence");
        minConfidence = double.TryParse(configuredFloor, NumberStyles.Float, CultureInfo.InvariantCulture, out var floor)
            && floor is >= 0 and <= 1
                ? floor
                : null;
        if (minConfidence is null && !string.IsNullOrWhiteSpace(configuredFloor))
        {
            ConfigurationWarning = $"The minimum confidence '{configuredFloor}' is not a number from 0 to 1, so it is not "
                + "applied and every detection passes it. Cameras report confidence as 0 to 1 with a dot for the point: "
                + "75 percent is 0.75.";
        }
    }

    public string? ConfigurationWarning { get; }

    public TriggerMatch? Match(DeviceEventSnapshot report)
    {
        var payload = report.Payload;
        if (!string.Equals(report.EventType, DeviceEventTypeTokens.CameraObjectDetected, StringComparison.Ordinal)
            || !Admits(objectClass, payload.ObjectClass)
            || !Admits(zone, payload.Zone)
            || payload.Confidence < minConfidence)
        {
            return null;
        }

        return new TriggerMatch(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["deviceId"] = report.LogicalDeviceId.ToString(),
                ["eventType"] = report.EventType,
                ["eventId"] = payload.EventId,
                ["objectClass"] = payload.ObjectClass,
                ["zone"] = payload.Zone,
                ["confidence"] = payload.Confidence,
            },
            CameraMatching.IntervalFor(
                minimumInterval, CameraMatching.Trimmed(payload.ObjectClass), CameraMatching.Trimmed(payload.Zone)));
    }

    private static bool Admits(string? filter, string? reported) =>
        filter is null || string.Equals(CameraMatching.Trimmed(reported), filter, StringComparison.OrdinalIgnoreCase);
}
