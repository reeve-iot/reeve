using System.Text.Json.Serialization;
using Reeve.Contracts;

namespace Reeve.PluginAbstractions;

public sealed record UserLocationSnapshot(
    Guid UserId,
    double Latitude,
    double Longitude,
    DateTimeOffset RecordedAtUtc,
    DeviceKind DeviceKind,
    string? ReporterLabel,
    IReadOnlyCollection<GeofenceEvent> GeofenceEvents);

public sealed record GeofenceEvent(
    Guid GeofenceId,
    string GeofenceName,
    GeofenceEventType EventType);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GeofenceEventType
{
    Enter,
    Leave
}

public interface IUserLocationFeed
{
    void Subscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler);
    void Unsubscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler);
    Task PublishAsync(UserLocationSnapshot snapshot, CancellationToken cancellationToken);
}
