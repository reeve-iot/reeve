using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(StateSnapshotWire))]
[JsonSerializable(typeof(TypedSnapshotWire))]
public sealed partial class PoolFeedJson : JsonSerializerContext;
