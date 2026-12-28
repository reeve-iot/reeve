using System.Globalization;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class DeviceEventMatcher(IReadOnlyDictionary<string, string> config) : IDeviceEventMatcher
{
    private readonly string? eventType = config.GetValueOrDefault("eventType");

    private readonly int? buttonIndex = int.TryParse(
        config.GetValueOrDefault("buttonIndex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
        ? index
        : null;

    public TriggerMatch? Match(DeviceEventSnapshot report)
    {
        if (eventType is not null && !string.Equals(report.EventType, eventType, StringComparison.Ordinal))
        {
            return null;
        }

        if (buttonIndex is { } wanted && report.Payload.ButtonIndex is { } pressed && pressed != wanted)
        {
            return null;
        }

        return new TriggerMatch(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = report.LogicalDeviceId.ToString(),
            ["eventType"] = report.EventType,
            ["eventId"] = report.EventId,
            ["buttonIndex"] = report.Payload.ButtonIndex,
            ["clickCount"] = report.Payload.ClickCount,
            ["sceneId"] = report.Payload.SceneId,
            ["steps"] = report.Payload.Steps,
        });
    }
}
