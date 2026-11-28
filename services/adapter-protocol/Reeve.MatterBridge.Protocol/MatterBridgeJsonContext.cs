using System.Text.Json.Serialization;

namespace Reeve.MatterBridge.Protocol;

/// <summary>Compile-time metadata for every Matter-bridge record, with the session plane's camelCase + omit-null
/// options; a record missing here fails the build at the helper that writes or reads it.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MatterBridgeExposeDevice))]
[JsonSerializable(typeof(MatterBridgeExposeSnapshot))]
[JsonSerializable(typeof(MatterBridgeExposeRemove))]
[JsonSerializable(typeof(MatterBridgeStateMessage))]
[JsonSerializable(typeof(MatterBridgeCanonicalCommand))]
[JsonSerializable(typeof(MatterBridgeSceneActivate))]
[JsonSerializable(typeof(MatterBridgeCommandResponse))]
[JsonSerializable(typeof(MatterBridgeSnapshotRequest))]
[JsonSerializable(typeof(MatterBridgeSnapshotResponse))]
[JsonSerializable(typeof(MatterBridgeMediaTicketRequest))]
[JsonSerializable(typeof(MatterBridgeMediaTicketResponse))]
[JsonSerializable(typeof(MatterBridgeCommissioningState))]
[JsonSerializable(typeof(MatterBridgeCommissioningRequest))]
[JsonSerializable(typeof(MatterBridgeFabricDescriptor))]
[JsonSerializable(typeof(MatterBridgeFabricList))]
[JsonSerializable(typeof(MatterBridgeFabricEvent))]
public sealed partial class MatterBridgeJsonContext : JsonSerializerContext
{
}
