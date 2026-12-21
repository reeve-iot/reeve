using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Serialization;

[JsonSerializable(typeof(PropertyRef))]
[JsonSerializable(typeof(ReplicasAlertMetadata))]
[JsonSerializable(typeof(PluginFaultAlertMetadata))]
[JsonSerializable(typeof(RaisedAlertMetadata))]
[JsonSerializable(typeof(RefusedAlertMetadata))]
[JsonSerializable(typeof(PoolAlertMetadata))]
[JsonSerializable(typeof(PoolDegradedAlertMetadata))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeRangeValue))]
internal sealed partial class ApplicationJsonContext : JsonSerializerContext;
