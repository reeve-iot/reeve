using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class FeedTargets
{
    public const string Subscribe = "host.feed.subscribe";
    public const string Unsubscribe = "host.feed.unsubscribe";
    public const string State = "plugin.feed.state";
    public const string Typed = "plugin.feed.typed";
}

[JsonConverter(typeof(FeedKindConverter))]
public enum FeedKind
{
    State,
    Typed,
}

internal sealed class FeedKindConverter : JsonStringEnumConverter<FeedKind>
{
    public FeedKindConverter()
        : base(namingPolicy: null, allowIntegerValues: false)
    {
    }
}

public sealed record FeedSubscribeRequest(Guid InstanceId, Guid SubscriptionId, FeedKind Kind);

public sealed record FeedUnsubscribeRequest(Guid InstanceId, Guid SubscriptionId);

public sealed record StateSnapshotWire(
    Guid LogicalDeviceId,
    string SourceId,
    string? StateJson,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? SourceTimestampUtc,
    IReadOnlyDictionary<string, string?>? CanonicalState);

public sealed record TypedSnapshotWire(
    Guid LogicalDeviceId,
    string SourceId,
    string DeviceType,
    bool Online,
    IReadOnlyDictionary<string, JsonElement> Properties,
    DateTimeOffset CapturedAtUtc);

public sealed record StateDeliveryRequest(Guid InstanceId, Guid SubscriptionId, StateSnapshotWire Snapshot);

public sealed record TypedDeliveryRequest(Guid InstanceId, Guid SubscriptionId, TypedSnapshotWire Snapshot);

public sealed record FeedDeliveryResponse(bool Known);
