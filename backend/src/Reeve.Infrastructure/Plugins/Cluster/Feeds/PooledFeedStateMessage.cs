using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.Feeds;

public static class PooledFeedKinds
{
    public const string State = "state";

    public const string Typed = "typed";
}

public sealed record PooledFeedStamp(Guid SourceId, long Version);

public sealed record PooledFeedStateMessage(
    string Kind,
    Guid LogicalDeviceId,
    string SourceId,
    DateTimeOffset CapturedAtUtc,
    string? StateJson,
    DateTimeOffset? SourceTimestampUtc,
    IReadOnlyDictionary<string, string?>? CanonicalState,
    string? DeviceType,
    bool? Online,
    IReadOnlyDictionary<string, JsonElement>? Properties,
    PooledFeedStamp? Stamp)
{
    public static PooledFeedStateMessage OfState(DeviceStateSnapshot snapshot) =>
        new(
            PooledFeedKinds.State, snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.CapturedAtUtc, snapshot.StateJson,
            snapshot.SourceTimestampUtc, snapshot.CanonicalState, null, null, null, null);

    public static PooledFeedStateMessage OfTyped(TypedDeviceSnapshot snapshot, PooledFeedStamp stamp) =>
        new(
            PooledFeedKinds.Typed, snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.CapturedAtUtc, null, null, null,
            snapshot.DeviceType, snapshot.Online, snapshot.Properties, stamp);

    public DeviceStateSnapshot ToState() =>
        new(LogicalDeviceId, SourceId, StateJson, CapturedAtUtc, SourceTimestampUtc) { CanonicalState = CanonicalState };

    public TypedDeviceSnapshot ToTyped() =>
        new(LogicalDeviceId, SourceId, DeviceType ?? string.Empty, Online ?? false, Properties ?? new Dictionary<string, JsonElement>(), CapturedAtUtc);
}
