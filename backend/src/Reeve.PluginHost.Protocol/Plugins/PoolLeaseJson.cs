using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(PoolBase64UrlBytesConverter), typeof(StrictStringEnumConverter<DeviceType>), typeof(StrictStringEnumConverter<CapabilityKind>)])]
[JsonSerializable(typeof(LeaseAcquireRequest))]
[JsonSerializable(typeof(LeaseAcquireResponse))]
[JsonSerializable(typeof(LeaseCheckRequest))]
[JsonSerializable(typeof(LeaseCheckResponse))]
[JsonSerializable(typeof(LeaseReleaseRequest))]
[JsonSerializable(typeof(LeaseLostNotice))]
[JsonSerializable(typeof(HolderTypedCommandRequest))]
[JsonSerializable(typeof(HolderRawCommandRequest))]
[JsonSerializable(typeof(HolderResyncRequest))]
public sealed partial class PoolLeaseJson : JsonSerializerContext;
