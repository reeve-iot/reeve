using System.Text.Json.Serialization;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Messages;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(PoolEmpty))]
public sealed partial class PoolProtocolJson : JsonSerializerContext
{
}
