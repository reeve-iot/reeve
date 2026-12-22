using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class CameraMotionMatcher : IDeviceEventMatcher
{
    private readonly string edge;
    private readonly string eventType;
    private readonly TimeSpan? minimumInterval;

    public CameraMotionMatcher(IReadOnlyDictionary<string, string> config)
    {
        var configuredEdge = config.GetValueOrDefault("edge");
        (edge, eventType) = CameraMotionEdge.IsStopped(configuredEdge)
            ? (CameraMotionEdge.Stopped, DeviceEventTypeTokens.CameraMotionStopped)
            : (CameraMotionEdge.Started, DeviceEventTypeTokens.CameraMotionStarted);
        minimumInterval = CameraMatching.MinimumInterval(config);

        if (edge == CameraMotionEdge.Started
            && !string.IsNullOrWhiteSpace(configuredEdge)
            && !CameraMotionEdge.IsStarted(configuredEdge))
        {
            ConfigurationWarning = $"The edge '{configuredEdge}' is neither started nor stopped. It is read as started.";
        }
    }

    public string? ConfigurationWarning { get; }

    public TriggerMatch? Match(DeviceEventSnapshot report)
    {
        if (!string.Equals(report.EventType, eventType, StringComparison.Ordinal))
        {
            return null;
        }

        return new TriggerMatch(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["deviceId"] = report.LogicalDeviceId.ToString(),
                ["eventType"] = report.EventType,
                ["eventId"] = report.Payload.EventId,
                ["stretchId"] = report.Payload.EventId,
                ["edge"] = edge,
            },
            CameraMatching.IntervalFor(minimumInterval, "motion"));
    }
}
