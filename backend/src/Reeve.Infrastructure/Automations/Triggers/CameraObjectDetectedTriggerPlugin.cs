using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class CameraObjectDetectedTriggerPlugin(
    IDeviceEventFeed eventFeed,
    IReadOnlyDictionary<string, string> config,
    ICooldownGate cooldownGate,
    ILogger<CameraObjectDetectedTriggerPlugin>? logger = null) : ITriggerPlugin
{
    private TriggerContext? _context;
    private Guid _deviceId;
    private Guid? _triggerId;
    private string? _objectClass;
    private string? _zone;
    private double? _minConfidence;
    private TimeSpan _cooldown;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _deviceId = Guid.Parse(config["deviceId"]);

        _triggerId = Guid.TryParse(config.GetValueOrDefault(TriggerSyncRunner.ReservedTriggerIdKey), out var row)
            ? row
            : null;

        _objectClass = Trimmed(config.GetValueOrDefault("objectClass"));
        _zone = Trimmed(config.GetValueOrDefault("zone"));

        var configuredFloor = config.GetValueOrDefault("minConfidence");
        var floorParsed = double.TryParse(
            configuredFloor, NumberStyles.Float, CultureInfo.InvariantCulture, out var floor);

        _minConfidence = floorParsed && floor is >= 0 and <= 1 ? floor : null;

        if (_minConfidence is null && !string.IsNullOrWhiteSpace(configuredFloor))
        {
            logger?.LogWarning(
                "Camera object trigger {TriggerId} on device {DeviceId} asks for a minimum confidence of "
                + "'{MinConfidence}', which is not a number from 0 to 1: the floor is not applied, so every "
                + "detection passes it. Cameras report confidence as 0 to 1 with a dot for the point, so 75 "
                + "percent is 0.75.",
                _triggerId, _deviceId, configuredFloor);
        }

        _cooldown = int.TryParse(
            config.GetValueOrDefault("cooldownSeconds"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;

        if (_cooldown > TimeSpan.Zero && _triggerId is null)
        {
            logger?.LogWarning(
                "Camera object trigger on device {DeviceId} asks for a {CooldownSeconds}s cooldown but the host "
                + "delivered no usable trigger id, so there is no key to claim: the cooldown is off for this "
                + "trigger and every detection will fire.",
                _deviceId, _cooldown.TotalSeconds);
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

        if (!string.Equals(snapshot.EventType, DeviceEventTypeTokens.CameraObjectDetected, StringComparison.Ordinal))
        {
            return;
        }

        var payload = snapshot.Payload;

        if (_objectClass is not null
            && !string.Equals(Trimmed(payload.ObjectClass), _objectClass, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_zone is not null && !string.Equals(Trimmed(payload.Zone), _zone, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_minConfidence is { } floor && payload.Confidence is { } confidence && confidence < floor)
        {
            return;
        }

        if (_context is null)
        {
            return;
        }

        if (!await TryClaimAsync(payload, cancellationToken))
        {
            if (logger is not null)
            {
                LogObjectFireInsideCooldown(logger, _triggerId, payload.ObjectClass, payload.Zone, _deviceId);
            }
            return;
        }

        if (logger is not null)
        {
            LogObjectFiring(logger, _triggerId, payload.ObjectClass, payload.Zone, _deviceId);
        }

        await _context.FireAsync(FireDedupKey.ForEventFire(snapshot), BuildEnvelope(snapshot), cancellationToken);
    }

    private static Dictionary<string, object?> BuildEnvelope(DeviceEventSnapshot snapshot)
        => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = snapshot.LogicalDeviceId.ToString(),
            ["eventType"] = snapshot.EventType,
            ["eventId"] = snapshot.Payload.EventId,
            ["objectClass"] = snapshot.Payload.ObjectClass,
            ["zone"] = snapshot.Payload.Zone,
            ["confidence"] = snapshot.Payload.Confidence,
        };

    private Task<bool> TryClaimAsync(DeviceEventPayload payload, CancellationToken cancellationToken)
    {
        if (_cooldown <= TimeSpan.Zero || _triggerId is not { } triggerId)
        {
            return Task.FromResult(true);
        }

        var key = CooldownKey.ForCameraDetection(triggerId, _deviceId, payload.ObjectClass, payload.Zone);
        return cooldownGate.TryClaimAsync(key, _cooldown, cancellationToken);
    }

    private static string? Trimmed(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public ValueTask DisposeAsync()
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera object trigger {TriggerId}: {ObjectClass} in {Zone} on device {DeviceId} falls inside the cooldown window; not firing.")]
    private static partial void LogObjectFireInsideCooldown(ILogger logger, Guid? triggerId, string? objectClass, string? zone, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera object trigger {TriggerId}: firing on {ObjectClass} in {Zone} from device {DeviceId}.")]
    private static partial void LogObjectFiring(ILogger logger, Guid? triggerId, string? objectClass, string? zone, Guid deviceId);
}

public sealed class CameraObjectDetectedTriggerPluginFactory(
    IDeviceEventFeed eventFeed,
    ICooldownGate cooldownGate,
    ILogger<CameraObjectDetectedTriggerPlugin>? logger = null) : ITriggerPluginFactory
{
    private const string StringFieldType = "String";

    public string TriggerTypeId => "CameraObjectDetected";
    public string DisplayName => "Camera — object detected";

    public string Description =>
        "Fires when a camera recognises something in frame — a person, a vehicle, an animal. Bind it to one "
        + "camera and narrow it by what was seen, by zone and by how sure the camera is. Any camera that "
        + "reports detections drives it; one that cannot simply never fires.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField(
            "deviceId", "Camera", PluginConfigFieldType.Text, true, false, null,
            "The camera whose detections start this automation. One trigger watches one camera — for two "
            + "gates, use two automations, or bind two triggers to one workflow and branch on "
            + "${trigger.deviceId}."),
        new PluginConfigField(
            "objectClass", "What was seen", PluginConfigFieldType.Text, false, false, null,
            "The kind of object to react to — for example person, vehicle or animal. Matched ignoring case. "
            + "Leave empty to fire on anything the camera recognises."),
        new PluginConfigField(
            "zone", "Zone", PluginConfigFieldType.Text, false, false, null,
            "The camera-reported zone name, matched ignoring case. Cameras report the zones an object is in "
            + "as a list and we keep one of them, so this matches only the first zone the camera reported "
            + "for that object: an object standing in two zones at once will not match the other one. A "
            + "detection that arrives without a zone never matches a zone filter, so a camera with no zones "
            + "configured fires nothing while this is set. Leave empty to fire regardless of zone."),
        new PluginConfigField(
            "minConfidence", "Minimum confidence", PluginConfigFieldType.Text, false, false, null,
            "A confidence floor between 0 and 1 — 0.75 means 'only when the camera is at least 75% sure'. A "
            + "detection that arrives without a confidence is not gated by the floor and still fires. Leave "
            + "empty not to filter on confidence."),
        new PluginConfigField(
            "cooldownSeconds", "Minimum interval between fires", PluginConfigFieldType.Integer, false, false, null,
            "After a fire, further detections of the same kind of object in the same zone on this camera are "
            + "ignored for this many seconds — a person loitering in the driveway sends one notification, not "
            + "forty. Counted across the whole installation, and it survives an edit of this trigger and a "
            + "restart. Leave empty or 0 for no interval."),
    };

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => new[]
    {
        new TriggerPayloadField("deviceId", StringFieldType, "The camera that saw it."),
        new TriggerPayloadField("eventType", StringFieldType, "Always camera.objectDetected."),
        new TriggerPayloadField(
            "eventId", StringFieldType,
            "The camera's own id for this detection. Feed it to the Get Camera Media URL block to link the "
            + "picture. Empty when the camera reports no id."),
        new TriggerPayloadField("objectClass", StringFieldType, "What was seen — person, vehicle, animal, …"),
        new TriggerPayloadField(
            "zone", StringFieldType,
            "The first zone the camera reported for the object. Empty when the camera has no zones."),
        new TriggerPayloadField(
            "confidence", "Number",
            "How sure the camera is, between 0 and 1. Empty when the camera reports none."),
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        => new CameraObjectDetectedTriggerPlugin(eventFeed, config, cooldownGate, logger);
}
