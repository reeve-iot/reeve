using System.Text.Json.Serialization;

namespace Reeve.Contracts.Automations;

/// <summary>Which of a detection's two files a notification points at. Wire format = STRING, spelled as the member
/// name: without the converter it serialises as an integer and a client comparing against "Snapshot" never matches.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CameraNotificationMediaKind>))]
public enum CameraNotificationMediaKind
{
    Snapshot,
    Clip,
}

/// <summary>The detection a notification is about, carried as fields rather than a link, so a client fetches the
/// picture under its own session. The web app renders it; the Android app shows the text only.</summary>
public sealed record CameraNotificationMedia(Guid DeviceId, string EventId, CameraNotificationMediaKind Kind);

/// <summary>The `notification` realtime frame. It had no declared type until this record — the web app mirrored an
/// anonymous object by hand, against a DTO name that never existed. Both clients now bind to this.</summary>
public sealed record AutomationNotificationEvent(string Title, string Message, string Level, DateTimeOffset Timestamp)
{
    /// <summary>The detection this is about, or null for every notification that is about nothing visual. New members
    /// belong here as init properties, so a client deserialising positionally is never what breaks.</summary>
    public CameraNotificationMedia? CameraMedia { get; init; }

    /// <summary>The id of the stored message this frame announces, the same one GET /api/notifications returns. Null
    /// when nothing was stored for it.</summary>
    public long? Id { get; init; }
}
