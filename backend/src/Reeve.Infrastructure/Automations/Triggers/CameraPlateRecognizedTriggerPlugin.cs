using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class CameraPlateRecognizedTriggerPlugin(
    IDeviceEventFeed eventFeed,
    IReadOnlyDictionary<string, string> config,
    ILogger<CameraPlateRecognizedTriggerPlugin>? logger = null) : ITriggerPlugin
{
    private TriggerContext? _context;
    private Guid _deviceId;
    private IReadOnlySet<string> _plates = new HashSet<string>(StringComparer.Ordinal);
    private PlateMatchMode _mode;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _deviceId = Guid.Parse(config["deviceId"]);
        _plates = PlateList.Parse(config.GetValueOrDefault("plates"));

        var configuredMode = config.GetValueOrDefault("matchMode");
        var modeRead = PlateList.TryParseMode(configuredMode, out _mode);

        if (!modeRead && !string.IsNullOrWhiteSpace(configuredMode))
        {
            logger?.LogWarning(
                "Camera plate trigger on device {DeviceId} asks to fire on '{MatchMode}', which is none of "
                + "inList, notInList or any: it is treated as inList, so it fires only for the plates listed "
                + "on this trigger and never for anything else.",
                _deviceId, configuredMode);
        }

        eventFeed.Subscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    private async Task OnEventAsync(DeviceEventSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.LogicalDeviceId != _deviceId)
        {
            return;
        }

        if (!string.Equals(snapshot.EventType, DeviceEventTypeTokens.CameraPlateRecognized, StringComparison.Ordinal))
        {
            return;
        }

        var plate = snapshot.Payload.Plate;
        if (string.IsNullOrWhiteSpace(plate))
        {
            return;
        }

        var matched = _plates.Contains(PlateList.Normalise(plate));
        var fires = _mode switch
        {
            PlateMatchMode.Any => true,
            PlateMatchMode.NotInList => !matched,
            _ => matched,
        };

        if (!fires || _context is null)
        {
            return;
        }

        if (logger is not null)
        {
            LogPlateFiring(logger, matched ? "watched" : "unwatched", _deviceId, _mode);
        }

        await _context.FireAsync(
            FireDedupKey.ForEventFire(snapshot), BuildEnvelope(snapshot, matched), cancellationToken);
    }

    private static Dictionary<string, object?> BuildEnvelope(DeviceEventSnapshot snapshot, bool matched)
        => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = snapshot.LogicalDeviceId.ToString(),
            ["eventType"] = snapshot.EventType,
            ["eventId"] = snapshot.Payload.EventId,
            ["plate"] = snapshot.Payload.Plate,
            ["plateScore"] = snapshot.Payload.PlateScore,
            ["zone"] = snapshot.Payload.Zone,
            ["matched"] = matched,
        };

    public ValueTask DisposeAsync()
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera plate trigger: firing on a {Matched} plate from device {DeviceId} in mode {Mode}.")]
    private static partial void LogPlateFiring(ILogger logger, string matched, Guid deviceId, PlateMatchMode mode);
}

public sealed class CameraPlateRecognizedTriggerPluginFactory(
    IDeviceEventFeed eventFeed,
    ILogger<CameraPlateRecognizedTriggerPlugin>? logger = null) : ITriggerPluginFactory
{
    private const string StringFieldType = "String";

    public string TriggerTypeId => "CameraPlateRecognized";
    public string DisplayName => "Camera — plate recognised";

    public string Description =>
        "Fires when a camera reads a vehicle registration number. Bind it to one camera and either list the "
        + "plates to watch for, or invert the list to catch one you do not know. Security: the plate arrives "
        + "from the camera's own workload over a broker that accepts anonymous publishers on the pod network, "
        + "so a forged plate is possible — weigh that before wiring this to something whose wrong answer is "
        + "an open gate rather than a light left on.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField(
            "deviceId", "Camera", PluginConfigFieldType.Text, true, false, null,
            "The camera whose plate readings start this automation. One trigger watches one camera — for two "
            + "gates, use two automations, or bind two triggers to one workflow and branch on "
            + "${trigger.deviceId}."),
        new PluginConfigField(
            "plates", "Plates to watch", PluginConfigFieldType.LargeText, false, false, null,
            "One registration number per line, and no names — this is a list of plates, nothing else; the "
            + "automation never learns whose car it is. Blank lines are ignored and the same plate written "
            + "twice counts once. Capitalisation, spaces and hyphens are ignored on both sides, so "
            + "'wx-12345' matches what the camera reads as 'WX 12345'."),
        new PluginConfigField(
            "matchMode", "When to fire", PluginConfigFieldType.Text, false, false, "inList",
            "inList — fire when the plate is one of the ones above. notInList — fire when it is not, which "
            + "is 'tell me when a car I do not know pulls up'. any — fire on every plate the camera reads, "
            + "and use the payload's 'matched' to tell the two apart. With an empty list, inList never fires "
            + "and notInList fires on every plate."),
    };

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => new[]
    {
        new TriggerPayloadField("deviceId", StringFieldType, "The camera that read it."),
        new TriggerPayloadField("eventType", StringFieldType, "Always camera.plateRecognized."),
        new TriggerPayloadField(
            "eventId", StringFieldType,
            "The camera's own id for the detection this plate belongs to. Feed it to the Get Camera Media "
            + "URL block to link the picture. Empty when the camera reports no id."),
        new TriggerPayloadField(
            "plate", StringFieldType, "The registration number exactly as the camera read it."),
        new TriggerPayloadField(
            "plateScore", "Number",
            "How sure the reader is, between 0 and 1. Empty when the camera reports none."),
        new TriggerPayloadField(
            "zone", StringFieldType,
            "The first zone the camera reported for the vehicle. Empty when the camera has no zones."),
        new TriggerPayloadField(
            "matched", "Boolean",
            "Whether the plate is on this trigger's list. Always true in inList mode and always false in "
            + "notInList mode — it earns its keep in any mode."),
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        => new CameraPlateRecognizedTriggerPlugin(eventFeed, config, logger);
}
