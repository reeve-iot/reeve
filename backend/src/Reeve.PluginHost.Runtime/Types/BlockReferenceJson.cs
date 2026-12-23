using System.Text.Json.Serialization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Household;

namespace Reeve.PluginHost.Types;

[JsonSerializable(typeof(DeviceRef))]
[JsonSerializable(typeof(RoomRef))]
internal sealed partial class BlockReferenceJson : JsonSerializerContext;
