using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>Closed set of stateless device event tokens — momentary signals with no persisted current value.
/// The <c>raw</c> token is the explicit escape hatch for actions the vocabulary does not cover.</summary>
public static class DeviceEventTypeTokens
{
    public const string ButtonSingleClick = "button.singleClick";
    public const string ButtonDoubleClick = "button.doubleClick";
    public const string ButtonTripleClick = "button.tripleClick";
    public const string ButtonHold = "button.hold";
    public const string ButtonRelease = "button.release";
    public const string SceneControllerScene = "sceneController.scene";

    /// <summary>A camera recognised something in frame. Carries <c>ObjectClass</c>, the <c>Zone</c> it was seen
    /// in and the detector's <c>Confidence</c>.</summary>
    public const string CameraObjectDetected = "camera.objectDetected";

    /// <summary>Activity in a camera zone ENDED. Carries the <c>Zone</c> that went quiet. Not the end of camera
    /// motion, which is <see cref="CameraMotionStopped"/>.</summary>
    public const string CameraZoneStopped = "camera.zoneStopped";

    /// <summary>Somebody pressed the doorbell button on a camera doorbell. Carries no detail of its own beyond
    /// the emitting device (a multi-button doorbell may also set <c>ButtonIndex</c>).</summary>
    public const string CameraDoorbellPressed = "camera.doorbellPressed";

    /// <summary>The doorbell/camera played a chime. Carries <c>ChimeSound</c> — the device's name for the tune
    /// that played, so an automation can react to a specific chime rather than to any chime.</summary>
    public const string CameraChimePlayed = "camera.chimePlayed";

    /// <summary>A camera read a vehicle registration number in frame; resolves AFTER the detection that saw the
    /// vehicle, so it is its own event carrying Plate, PlateScore, Zone and EventId. Canonical-only — no Matter counterpart.</summary>
    public const string CameraPlateRecognized = "camera.plateRecognized";

    /// <summary>A camera HEARD something it can name — a dog, a smoke alarm, a baby. Carries <c>SoundClass</c> and
    /// <c>Confidence</c>. Not objectDetected: a bark behind the fence is not a dog in frame.</summary>
    public const string CameraSoundDetected = "camera.soundDetected";

    /// <summary>Motion is visible on this camera now: a heartbeat sent every <see cref="CameraMotionReporting.RepeatEvery"/>
    /// while it lasts, handed to the motion gate and never published; silence ends it. Camera devices only.</summary>
    public const string CameraMotionDetected = "camera.motionDetected";

    /// <summary>A counted motion stretch began. Published only by the host; a plugin that sends it is refused.
    /// <c>EventId</c> is the stretch id and the event's observed-at is the onset.</summary>
    public const string CameraMotionStarted = "camera.motionStarted";

    /// <summary>A counted motion stretch ended. Published only by the host; a plugin that sends it is refused.
    /// <c>EventId</c> is the stretch id and pairs it with its <see cref="CameraMotionStarted"/>.</summary>
    public const string CameraMotionStopped = "camera.motionStopped";

    public const string Raw = "raw";

    public static IReadOnlyCollection<string> All { get; } = new[]
    {
        ButtonSingleClick,
        ButtonDoubleClick,
        ButtonTripleClick,
        ButtonHold,
        ButtonRelease,
        SceneControllerScene,
        CameraObjectDetected,
        CameraZoneStopped,
        CameraDoorbellPressed,
        CameraChimePlayed,
        CameraPlateRecognized,
        CameraSoundDetected,
        CameraMotionDetected,
        CameraMotionStarted,
        CameraMotionStopped,
        Raw,
    };

    /// <summary>The closed (non-raw) token set — every token that carries structured semantic meaning.</summary>
    public static IReadOnlyCollection<string> KnownTypes { get; } = new[]
    {
        ButtonSingleClick,
        ButtonDoubleClick,
        ButtonTripleClick,
        ButtonHold,
        ButtonRelease,
        SceneControllerScene,
        CameraObjectDetected,
        CameraZoneStopped,
        CameraDoorbellPressed,
        CameraChimePlayed,
        CameraPlateRecognized,
        CameraSoundDetected,
        CameraMotionDetected,
        CameraMotionStarted,
        CameraMotionStopped,
    };
}

/// <summary>The timing a camera-motion reporter and the host's motion gate agree on.</summary>
public static class CameraMotionReporting
{
    /// <summary>How often a reporter repeats <see cref="DeviceEventTypeTokens.CameraMotionDetected"/> while motion lasts.</summary>
    public static TimeSpan RepeatEvery { get; } = TimeSpan.FromSeconds(2);

    /// <summary>How long after the last heartbeat from any source the camera's motion stretch ends. It tolerates two lost repeats.</summary>
    public static TimeSpan Hold { get; } = TimeSpan.FromSeconds(6);
}

/// <summary>Structured payload for a <see cref="DeviceEventOccurredEvent"/>; unused fields are null. Confidence
/// is policed on the ingest path, not by DataAnnotations, so a plugin reporting 92 for 0.92 is dropped.</summary>
public sealed record DeviceEventPayload(
    int? ButtonIndex = null,
    int? ClickCount = null,
    string? SceneId = null,
    string? Raw = null,
    string? ObjectClass = null,
    string? Zone = null,
    [property: Range(0.0, 1.0)] double? Confidence = null,
    string? ChimeSound = null)
{
    /// <summary>The producer's own identifier for this event — Frigate's tracked-object id, for instance.
    /// <see langword="null"/> when the producer reports none, which is most of them.</summary>
    public string? EventId { get; init; }

    /// <summary>The vehicle registration number the camera's reader returned, as characters (camera.plateRecognized).
    /// Personal data about whoever owns the vehicle; the camera automations design covers retention and exposure.</summary>
    public string? Plate { get; init; }

    /// <summary>The reader's confidence in <see cref="Plate"/>, 0..1. Same trust boundary as <see cref="Confidence"/> —
    /// an out-of-range value is dropped on ingest by <c>InfrastructureDeviceEventSink</c> and the event is kept.</summary>
    [Range(0.0, 1.0)] public double? PlateScore { get; init; }

    /// <summary>What the camera heard, as the classifier names it — <c>bark</c>, <c>crying</c>, <c>fire_alarm</c>
    /// (camera.soundDetected). A label the detector read, never a class seen in frame.</summary>
    public string? SoundClass { get; init; }
}

/// <summary>A stateless momentary device event. NOT a state change — there is no current value to persist or
/// compare; it rides its own realtime channel and feeds the automation trigger feed.</summary>
public sealed record DeviceEventOccurredEvent(
    Guid DeviceId,
    string EventType,
    DeviceEventPayload Payload,
    DateTimeOffset OccurredAtUtc);

/// <summary>One persisted device-event history row. The flattened payload mirrors <see cref="DeviceEventPayload"/>,
/// unused fields null, most-recent-first.</summary>
public sealed record DeviceEventLogResponse(
    Guid Id,
    Guid DeviceId,
    string EventType,
    int? ButtonIndex,
    int? ClickCount,
    string? SceneId,
    string? Raw,
    DateTimeOffset OccurredAtUtc,
    string? ObjectClass = null,
    string? Zone = null,
    [property: Range(0.0, 1.0)] double? Confidence = null,
    string? ChimeSound = null)
{
    /// <summary>The producer's identifier for this event, as persisted. Mirrors
    /// <see cref="DeviceEventPayload.EventId"/>, and is an init property for the same reason.</summary>
    public string? EventId { get; init; }

    /// <summary>The registration number read from a vehicle (camera.plateRecognized). Personal data —
    /// this history row is the camera automations design's 90-day retention sink.</summary>
    public string? Plate { get; init; }

    /// <summary>The reader's confidence in <see cref="Plate"/>, 0..1. Already policed on ingest — see
    /// <see cref="DeviceEventPayload.PlateScore"/>.</summary>
    [Range(0.0, 1.0)] public double? PlateScore { get; init; }

    /// <summary>What the camera heard, as the classifier named it (camera.soundDetected). Mirrors
    /// <see cref="DeviceEventPayload.SoundClass"/>.</summary>
    public string? SoundClass { get; init; }
}
