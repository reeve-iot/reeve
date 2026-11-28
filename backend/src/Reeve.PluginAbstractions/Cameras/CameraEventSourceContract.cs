using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginAbstractions.Cameras;

/// <summary>What a camera's plugin and a plugin reporting events for that camera say to each other over the
/// peer channel. Vendor-neutral: an owner publishes what it is told and never learns whose detector spoke.</summary>
public static class CameraEventSourceContract
{
    /// <summary>Bumped only for a change a current owner could not read. An owner refuses anything else,
    /// because a frame it half-understands would publish half a camera's state.</summary>
    public const int ProtocolVersion = 1;

    public const string AttachVerb = "attach";
    public const string StateVerb = "state";
    public const string EventVerb = "event";
    public const string HeartbeatVerb = "heartbeat";
    public const string DetachVerb = "detach";

    private static CameraEventSourceJsonContext Wire => CameraEventSourceJsonContext.Default;

    public static string Write(CameraEventSourceRequest request)
        => JsonSerializer.Serialize(request, Wire.CameraEventSourceRequest);

    public static string Write(CameraEventSourceReply reply)
        => JsonSerializer.Serialize(reply, Wire.CameraEventSourceReply);

    /// <summary>Null for anything that is not a readable request, so a malformed payload is answered with a
    /// refusal rather than an exception the host would mask as a generic peer failure.</summary>
    public static CameraEventSourceRequest? ReadRequest(string json) => Read(json, Wire.CameraEventSourceRequest);

    /// <summary>Null for anything that is not a readable reply, so an owner answering nonsense is handled on
    /// the same path as one that did not answer at all.</summary>
    public static CameraEventSourceReply? ReadReply(string json) => Read(json, Wire.CameraEventSourceReply);

    private static T? Read<T>(string json, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One frame from an event source to a camera's owner. <paramref name="DeviceSourceId"/> rides on
/// every verb, so a frame addressed to another camera is refused instead of landing on this one.</summary>
public sealed record CameraEventSourceRequest(
    int ProtocolVersion,
    string Verb,
    string DeviceSourceId,
    CameraEventSourceAttach? Attach = null,
    CameraEventSourceState? State = null,
    CameraEventSourceEvent? Event = null);

/// <summary>The opening frame. <paramref name="TtlSeconds"/> is how long the owner should keep believing in
/// this source without hearing from it — a crashed source cannot detach, so it has to expire instead.</summary>
public sealed record CameraEventSourceAttach(
    string ProviderTypeId,
    int TtlSeconds,
    bool Motion = false,
    bool MotionDetection = false);

/// <summary>The source's half of the camera's canonical state; null means "not known", never "off".
/// Availability is deliberately absent: whether the camera is reachable is its own plugin's answer.</summary>
public sealed record CameraEventSourceState(
    bool? Motion = null,
    bool? MotionDetection = null);

/// <summary>One momentary event, flattened to the fields a camera can report. The owner maps this onto the
/// canonical event and refuses a type it does not know, so a source cannot invent one.</summary>
public sealed record CameraEventSourceEvent(
    string EventType,
    DateTimeOffset OccurredAtUtc,
    string? ObjectClass = null,
    string? Zone = null,
    double? Confidence = null,
    string? SoundClass = null);

/// <summary>The owner's answer. <paramref name="Attached"/> tells a heartbeat whether the owner still
/// believes in this source, which is how a source learns that the owner restarted under it.</summary>
public sealed record CameraEventSourceReply(
    bool Accepted,
    string? Reason = null,
    bool Attached = false,
    string? CameraName = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CameraEventSourceRequest))]
[JsonSerializable(typeof(CameraEventSourceReply))]
internal sealed partial class CameraEventSourceJsonContext : JsonSerializerContext
{
}
