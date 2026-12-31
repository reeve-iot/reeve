using System.Collections.Frozen;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public sealed record TriggerTypeInfo(
    string Id,
    string DisplayName,
    string Description,
    IReadOnlyList<PluginConfigField> ConfigurationSchema,
    IReadOnlyList<TriggerPayloadField> FirePayloadSchema);

public static class BuiltInTriggerTypeCatalogue
{
    private const string StringFieldType = "String";
    private const string NumberFieldType = "Number";
    private const string CameraLabel = "Camera";
    private const string DeviceIdKey = "deviceId";
    private const string EventTypeKey = "eventType";
    private const string EventIdKey = "eventId";

    public static IReadOnlyList<TriggerTypeInfo> All { get; } =
    [
        new TriggerTypeInfo(
            BuiltInTriggerTypes.CameraSoundDetected,
            "Camera — sound detected",
            "Fires when a camera hears a sound it can name — a baby crying, a dog barking, a smoke alarm. Bind it "
                + "to one camera and list the sounds to react to. Any camera that classifies audio drives it; one "
                + "that cannot simply never fires.",
            [
                new PluginConfigField(
                    DeviceIdKey, CameraLabel, PluginConfigFieldType.Text, true, false, null,
                    "The camera whose microphone starts this automation. One trigger watches one camera — for two "
                    + "rooms, use two automations, or bind two triggers to one workflow and branch on "
                    + "${trigger.deviceId}."),
                new PluginConfigField(
                    "soundClass", "What was heard", PluginConfigFieldType.Text, false, false, null,
                    "The sounds to react to, as the camera names them — for example crying, bark or fire_alarm. "
                    + "Separate several with commas; each is matched ignoring case. A sound the camera reports "
                    + "without a name never matches. Leave empty to fire on every sound the camera hears."),
                new PluginConfigField(
                    "cooldownSeconds", "Minimum interval between fires", PluginConfigFieldType.Integer, false, false, null,
                    "After a fire, further reports of the same sound on this camera are ignored for this many seconds "
                    + "— a crying fit sends one notification, not twenty. A different sound has its own interval. "
                    + "Counted across the whole installation, and it survives an edit of this trigger and a restart. "
                    + "Leave empty or 0 for no interval."),
            ],
            [
                new TriggerPayloadField(DeviceIdKey, StringFieldType, "The camera that heard it."),
                new TriggerPayloadField(EventTypeKey, StringFieldType, "Always camera.soundDetected."),
                new TriggerPayloadField(
                    EventIdKey, StringFieldType,
                    "The camera's own id for this sound event. Empty when the camera reports no id."),
                new TriggerPayloadField(
                    "soundClass", StringFieldType,
                    "What was heard, exactly as the camera named it — crying, bark, fire_alarm, …"),
            ]),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.StateChange,
            "State Change Trigger",
            "Triggers when a device capability state (or helper value) changes.",
            [
                new PluginConfigField(DeviceIdKey, "Device ID", PluginConfigFieldType.Text, false, false, null, "The unique ID of the device to observe. Omit and provide helperId instead to observe a helper."),
                new PluginConfigField("helperId", "Helper ID", PluginConfigFieldType.Text, false, false, null, "The unique ID of the helper to observe. Mutually exclusive with deviceId."),
                new PluginConfigField("capabilityKey", "Capability Key", PluginConfigFieldType.Text, false, false, null, "The helper value key (defaults to 'value'). A device trigger ignores it and observes canonicalCapabilityKey."),
                new PluginConfigField("canonicalCapabilityKey", "Canonical Capability Key", PluginConfigFieldType.Text, false, false, null, "Optional canonical capability path (e.g. 'switch.channels[0].isOn', 'sensor.temperature'). When set, the trigger reads canonical device state and fromValue/toValue are canonical values."),
                new PluginConfigField("fromValue", "From Value", PluginConfigFieldType.Text, false, false, null, "Optional. The state value to change FROM. Cannot be combined with an operator other than 'eq'."),
                new PluginConfigField("operator", "Operator", PluginConfigFieldType.Text, false, false, "eq", "How the observed value is compared with To Value: 'eq' (default), 'ne', 'gt', 'gte', 'lt', 'lte'. The four numeric operators require both sides to parse as numbers. The trigger fires when the comparison STARTS holding, so a threshold fires on the crossing and not again while the value stays past it."),
                new PluginConfigField("toValue", "To Value", PluginConfigFieldType.Text, true, false, null, "The state value to change TO."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.Sun,
            "Sun Trigger",
            "Triggers on sunrise or sunset.",
            [
                new PluginConfigField("event", "Event", PluginConfigFieldType.Text, true, false, "Sunrise", "Whether to trigger on sunrise or sunset (Sunrise/Sunset)."),
                new PluginConfigField("offsetMinutes", "Offset (minutes)", PluginConfigFieldType.Integer, false, false, "0", "Positive or negative offset in minutes."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.CameraMotion,
            "Camera — motion",
            "Fires when motion starts or stops on a camera, whichever of its sources saw it. Bind it to one camera "
                + "and pick the edge. Each stretch of motion has one start and one stop, however long it lasts.",
            [
                new PluginConfigField(
                    DeviceIdKey, CameraLabel, PluginConfigFieldType.Text, true, false, null,
                    "The camera whose motion starts this automation. One trigger watches one camera — for two rooms, "
                    + "use two automations, or bind two triggers to one workflow and branch on ${trigger.deviceId}."),
                new PluginConfigField(
                    "edge", "When", PluginConfigFieldType.Text, false, false, CameraMotionEdge.Started,
                    "started fires when motion begins, stopped when it has ended — no source has seen movement for a "
                    + "few seconds. Use two triggers to react to both, and pair them with ${trigger.stretchId}."),
                new PluginConfigField(
                    "cooldownSeconds", "Minimum interval between fires", PluginConfigFieldType.Integer, false, false, null,
                    "After a fire, further fires of this trigger on this camera are ignored for this many seconds. "
                    + "Counted across the whole installation, and it survives an edit of this trigger and a restart. "
                    + "Leave empty or 0 for no interval."),
            ],
            [
                new TriggerPayloadField(DeviceIdKey, StringFieldType, "The camera that saw the motion."),
                new TriggerPayloadField(EventTypeKey, StringFieldType, "camera.motionStarted or camera.motionStopped."),
                new TriggerPayloadField(EventIdKey, StringFieldType, "The stretch id; the same as stretchId."),
                new TriggerPayloadField(
                    "stretchId", StringFieldType,
                    "Identifies one stretch of motion. The start and the stop of a stretch carry the same id, so a "
                    + "workflow can pair them."),
                new TriggerPayloadField("edge", StringFieldType, "started or stopped, as this trigger is configured."),
            ]),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.CameraPlateRecognized,
            "Camera — plate recognised",
            "Fires when a camera reads a vehicle registration number. Bind it to one camera and either list the "
                + "plates to watch for, or invert the list to catch one you do not know. Security: the plate arrives "
                + "from the camera's own workload over a broker that accepts anonymous publishers on the pod network, "
                + "so a forged plate is possible — weigh that before wiring this to something whose wrong answer is "
                + "an open gate rather than a light left on.",
            [
                new PluginConfigField(
                    DeviceIdKey, CameraLabel, PluginConfigFieldType.Text, true, false, null,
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
            ],
            [
                new TriggerPayloadField(DeviceIdKey, StringFieldType, "The camera that read it."),
                new TriggerPayloadField(EventTypeKey, StringFieldType, "Always camera.plateRecognized."),
                new TriggerPayloadField(
                    EventIdKey, StringFieldType,
                    "The camera's own id for the detection this plate belongs to. Feed it to the Get Camera Media "
                    + "URL block to link the picture. Empty when the camera reports no id."),
                new TriggerPayloadField(
                    "plate", StringFieldType, "The registration number exactly as the camera read it."),
                new TriggerPayloadField(
                    "plateScore", NumberFieldType,
                    "How sure the reader is, between 0 and 1. Empty when the camera reports none."),
                new TriggerPayloadField(
                    "zone", StringFieldType,
                    "The first zone the camera reported for the vehicle. Empty when the camera has no zones."),
                new TriggerPayloadField(
                    "matched", "Boolean",
                    "Whether the plate is on this trigger's list. Always true in inList mode and always false in "
                    + "notInList mode — it earns its keep in any mode."),
            ]),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.Webhook,
            "Webhook Trigger",
            "Triggers based on an incoming HTTP request.",
            [
                new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, "A unique identifier for this webhook endpoint."),
                new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, "An optional secret to validate incoming requests via X-Webhook-Secret header."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.DeviceEvent,
            "Device Event Trigger",
            "Triggers when a scene controller or button device emits a stateless event (click, hold, dial rotation, scene activation).",
            [
                new PluginConfigField(DeviceIdKey, "Device ID", PluginConfigFieldType.Text, true, false, null, "The unique ID of the scene controller or button device to observe."),
                new PluginConfigField(EventTypeKey, "Event Type", PluginConfigFieldType.Text, false, false, null, "The event type token (e.g. 'button.singleClick', 'button.hold', 'dial.rotated', 'sceneController.scene'). Leave empty to fire on any event from this device, dial rotation included."),
                new PluginConfigField("buttonIndex", "Button Index", PluginConfigFieldType.Text, false, false, null, "Optional 0-based button or dial index filter. Leave empty to fire on any button or dial."),
            ],
            [
                new TriggerPayloadField(DeviceIdKey, StringFieldType, "The logical device that emitted the event."),
                new TriggerPayloadField(EventTypeKey, StringFieldType, "The event token, e.g. button.singleClick or sceneController.scene."),
                new TriggerPayloadField(EventIdKey, StringFieldType, "The producer's identifier for this event, when it reports one."),
                new TriggerPayloadField("buttonIndex", NumberFieldType, "0-based button or dial index on a multi-button device."),
                new TriggerPayloadField("clickCount", NumberFieldType, "Number of clicks in the gesture, when the device reports one."),
                new TriggerPayloadField("sceneId", StringFieldType, "Scene identifier for a sceneController.scene event."),
                new TriggerPayloadField("steps", NumberFieldType, "Signed number of steps a dial turned, positive clockwise. Set only on dial.rotated."),
            ]),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.Cron,
            "Schedule Trigger",
            "Triggers based on a cron schedule.",
            [
                new PluginConfigField("cronExpression", "Cron Expression", PluginConfigFieldType.Text, true, false, null, "Standard cron expression (e.g. '0 12 * * *' for noon daily)."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.GeofenceLeave,
            "Geofence Leave Trigger",
            "Triggers when a user leaves a geofence.",
            [
                new PluginConfigField("geofenceId", "Geofence ID", PluginConfigFieldType.Text, false, false, null, "Optional. The unique ID of the geofence. If empty, triggers for any geofence."),
                new PluginConfigField("userId", "User ID", PluginConfigFieldType.Text, false, false, null, "Optional. If empty, defaults to the automation owner's user ID. Must match the automation owner — other users' IDs are not permitted."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.GeofenceEnter,
            "Geofence Enter Trigger",
            "Triggers when a user enters a geofence.",
            [
                new PluginConfigField("geofenceId", "Geofence ID", PluginConfigFieldType.Text, false, false, null, "Optional. The unique ID of the geofence. If empty, triggers for any geofence."),
                new PluginConfigField("userId", "User ID", PluginConfigFieldType.Text, false, false, null, "Optional. If empty, defaults to the automation owner's user ID. Must match the automation owner — other users' IDs are not permitted."),
            ],
            []),
        new TriggerTypeInfo(
            BuiltInTriggerTypes.CameraObjectDetected,
            "Camera — object detected",
            "Fires when a camera recognises something in frame — a person, a vehicle, an animal. Bind it to one "
                + "camera and narrow it by what was seen, by zone and by how sure the camera is. Any camera that "
                + "reports detections drives it; one that cannot simply never fires.",
            [
                new PluginConfigField(
                    DeviceIdKey, CameraLabel, PluginConfigFieldType.Text, true, false, null,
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
            ],
            [
                new TriggerPayloadField(DeviceIdKey, StringFieldType, "The camera that saw it."),
                new TriggerPayloadField(EventTypeKey, StringFieldType, "Always camera.objectDetected."),
                new TriggerPayloadField(
                    EventIdKey, StringFieldType,
                    "The camera's own id for this detection. Feed it to the Get Camera Media URL block to link the "
                    + "picture. Empty when the camera reports no id."),
                new TriggerPayloadField("objectClass", StringFieldType, "What was seen — person, vehicle, animal, …"),
                new TriggerPayloadField(
                    "zone", StringFieldType,
                    "The first zone the camera reported for the object. Empty when the camera has no zones."),
                new TriggerPayloadField(
                    "confidence", NumberFieldType,
                    "How sure the camera is, between 0 and 1. Empty when the camera reports none."),
            ]),
    ];

    private static readonly FrozenDictionary<string, TriggerTypeInfo> ById =
        All.ToFrozenDictionary(type => type.Id, StringComparer.OrdinalIgnoreCase);

    public static TriggerTypeInfo? Find(string triggerTypeId) => ById.GetValueOrDefault(triggerTypeId);
}
