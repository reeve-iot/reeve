using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class CameraPlateMatcher : IDeviceEventMatcher
{
    private readonly IReadOnlySet<string> plates;
    private readonly PlateMatchMode mode;

    public CameraPlateMatcher(IReadOnlyDictionary<string, string> config)
    {
        plates = PlateList.Parse(config.GetValueOrDefault("plates"));
        var configuredMode = config.GetValueOrDefault("matchMode");
        if (!PlateList.TryParseMode(configuredMode, out mode) && !string.IsNullOrWhiteSpace(configuredMode))
        {
            ConfigurationWarning = $"The match mode '{configuredMode}' is none of inList, notInList or any. It is read as "
                + "inList, so only the listed plates start the automation.";
        }
    }

    public string? ConfigurationWarning { get; }

    public TriggerMatch? Match(DeviceEventSnapshot report)
    {
        var plate = report.Payload.Plate;
        if (!string.Equals(report.EventType, DeviceEventTypeTokens.CameraPlateRecognized, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(plate))
        {
            return null;
        }

        var listed = plates.Contains(PlateList.Normalise(plate));
        var fires = mode switch
        {
            PlateMatchMode.Any => true,
            PlateMatchMode.NotInList => !listed,
            _ => listed,
        };
        if (!fires)
        {
            return null;
        }

        return new TriggerMatch(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = report.LogicalDeviceId.ToString(),
            ["eventType"] = report.EventType,
            ["eventId"] = report.Payload.EventId,
            ["plate"] = plate,
            ["plateScore"] = report.Payload.PlateScore,
            ["zone"] = report.Payload.Zone,
            ["matched"] = listed,
        });
    }
}
