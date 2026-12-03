using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(FeedSubscribeRequest))]
[JsonSerializable(typeof(FeedUnsubscribeRequest))]
[JsonSerializable(typeof(StateSnapshotWire))]
[JsonSerializable(typeof(TypedSnapshotWire))]
[JsonSerializable(typeof(StateDeliveryRequest))]
[JsonSerializable(typeof(TypedDeliveryRequest))]
[JsonSerializable(typeof(FeedDeliveryResponse))]
public sealed partial class PoolFeedJson : JsonSerializerContext;
