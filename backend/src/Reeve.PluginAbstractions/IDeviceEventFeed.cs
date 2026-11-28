using Reeve.Contracts;

namespace Reeve.PluginAbstractions;

/// <summary>In-process pub/sub feed for stateless device events such as button clicks, mirroring
/// <see cref="IDeviceStateFeed"/> but carrying <see cref="DeviceEventSnapshot"/>.</summary>
public interface IDeviceEventFeed
{
    void Subscribe(Func<DeviceEventSnapshot, CancellationToken, Task> handler);
    void Unsubscribe(Func<DeviceEventSnapshot, CancellationToken, Task> handler);
}

/// <summary>A momentary device event with NO "current value" semantics: never persist it or compare it edge to
/// edge. <c>OccurredAtUtc</c> is stamped per-replica, so only the cluster-stable members may key a dedup.</summary>
public sealed record DeviceEventSnapshot(
    Guid LogicalDeviceId,
    string EventType,
    DeviceEventPayload Payload,
    DateTimeOffset OccurredAtUtc,
    string? RawPayload = null,
    DateTimeOffset? ObservedAtUtc = null)
{
    /// <summary>The producer's identifier for this event, forwarded from <see cref="Payload"/> rather than
    /// stored separately — one source of truth, so the dedup key and the history row can never disagree.</summary>
    public string? EventId => Payload.EventId;
}
