using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Grains.PoolCluster;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(InitializeMembershipRequest))]
[JsonSerializable(typeof(SiloRequest))]
[JsonSerializable(typeof(InsertRowRequest))]
[JsonSerializable(typeof(UpdateRowRequest))]
[JsonSerializable(typeof(CleanupRequest))]
[JsonSerializable(typeof(RowWriteResult))]
[JsonSerializable(typeof(MembershipEntryWire))]
[JsonSerializable(typeof(MembershipDataWire))]
[JsonSerializable(typeof(GrainStateKey))]
[JsonSerializable(typeof(GrainStateWriteRequest))]
[JsonSerializable(typeof(GrainStateClearRequest))]
[JsonSerializable(typeof(GrainStateRead))]
[JsonSerializable(typeof(GrainStateWritten))]
[JsonSerializable(typeof(GrainStateConflict))]
[JsonSerializable(typeof(PoolCertificateWire))]
public sealed partial class PoolClusterJson : JsonSerializerContext;
