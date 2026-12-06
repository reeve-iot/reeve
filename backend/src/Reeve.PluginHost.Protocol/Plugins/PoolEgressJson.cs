using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(PoolEgressSettings))]
[JsonSerializable(typeof(EgressAdmitRequest))]
[JsonSerializable(typeof(EgressAdmitResponse))]
[JsonSerializable(typeof(TlsRootsResponse))]
[JsonSerializable(typeof(TlsRejectedRequest))]
[JsonSerializable(typeof(TlsAcceptedRequest))]
public sealed partial class PoolEgressJson : JsonSerializerContext;
