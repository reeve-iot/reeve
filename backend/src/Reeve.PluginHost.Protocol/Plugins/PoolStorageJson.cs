using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(PoolBase64UrlBytesConverter)])]
[JsonSerializable(typeof(StorageKeyRequest))]
[JsonSerializable(typeof(StorageFlagResponse))]
[JsonSerializable(typeof(StorageMetadataWire))]
[JsonSerializable(typeof(StorageMetadataResponse))]
[JsonSerializable(typeof(StorageLimitsResponse))]
[JsonSerializable(typeof(StoragePutRequest))]
[JsonSerializable(typeof(StorageHandleRequest))]
[JsonSerializable(typeof(StorageReadOpenResponse))]
[JsonSerializable(typeof(StorageChunkResponse))]
[JsonSerializable(typeof(StorageWriteOpenRequest))]
[JsonSerializable(typeof(StorageWriteOpenResponse))]
[JsonSerializable(typeof(StorageWriteChunkRequest))]
[JsonSerializable(typeof(StorageListOpenRequest))]
[JsonSerializable(typeof(StorageListResponse))]
public sealed partial class PoolStorageJson : JsonSerializerContext;
