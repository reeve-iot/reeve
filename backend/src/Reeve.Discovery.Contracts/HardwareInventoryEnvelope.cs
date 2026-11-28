using System.Text.Json.Serialization;

namespace Reeve.Discovery.Contracts;

/// <summary>On-wire envelope for node-attributed hardware inventory — a separate path from
/// <see cref="DiscoveryCandidateEnvelope"/> (deduplicated by <c>(NodeName, DevicePath)</c>, not <c>(Type, Identifier)</c>), letting the install wizard offer real device paths per node.</summary>
public sealed record HardwareInventoryEnvelope(
    [property: JsonPropertyName("nodeName")]
    string NodeName,

    [property: JsonPropertyName("deviceKind")]
    string DeviceKind,

    [property: JsonPropertyName("devicePath")]
    string DevicePath,

    [property: JsonPropertyName("label")]
    string? Label,

    [property: JsonPropertyName("attributes")]
    IReadOnlyDictionary<string, object?> Attributes,

    [property: JsonPropertyName("observedAtUtc")]
    DateTimeOffset ObservedAtUtc,

    [property: JsonPropertyName("schemaVersion")]
    string SchemaVersion = "1"
);
