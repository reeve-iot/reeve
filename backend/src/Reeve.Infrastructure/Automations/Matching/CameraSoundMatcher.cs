using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class CameraSoundMatcher(IReadOnlyDictionary<string, string> config) : IDeviceEventMatcher
{
    private readonly IReadOnlySet<string> soundClasses = SoundClassList.Parse(config.GetValueOrDefault("soundClass"));
    private readonly TimeSpan? minimumInterval = CameraMatching.MinimumInterval(config);

    public TriggerMatch? Match(DeviceEventSnapshot report)
    {
        var heard = SoundClassList.Normalise(report.Payload.SoundClass);
        if (!string.Equals(report.EventType, DeviceEventTypeTokens.CameraSoundDetected, StringComparison.Ordinal)
            || (soundClasses.Count > 0 && (heard is null || !soundClasses.Contains(heard))))
        {
            return null;
        }

        return new TriggerMatch(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["deviceId"] = report.LogicalDeviceId.ToString(),
                ["eventType"] = report.EventType,
                ["eventId"] = report.Payload.EventId,
                ["soundClass"] = report.Payload.SoundClass,
            },
            CameraMatching.IntervalFor(minimumInterval, heard));
    }
}
