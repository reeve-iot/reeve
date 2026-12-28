using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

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

    /// <summary>How far a dial turned, positive clockwise (dial.rotated). Mirrors
    /// <see cref="DeviceEventPayload.Steps"/>.</summary>
    public int? Steps { get; init; }
}
