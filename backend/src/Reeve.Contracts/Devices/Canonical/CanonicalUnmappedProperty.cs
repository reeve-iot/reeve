using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Value type of a <see cref="CanonicalUnmappedProperty"/>; serializes as its PascalCase
/// member-name string via <see cref="JsonStringEnumConverter{TEnum}"/> — never persisted numerically.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UnmappedPropertyValueType>))]
public enum UnmappedPropertyValueType
{
    /// <summary>Opaque text.</summary>
    String,

    /// <summary>A numeric value.</summary>
    Number,

    /// <summary>A boolean value.</summary>
    Boolean,

    /// <summary>A structured JSON blob.</summary>
    Json,

    /// <summary>One of a vendor-declared set of allowed string values.</summary>
    Enum
}

/// <summary>Deliberate vendor-raw escape hatch: usable only via raw-property blocks, never as a typed
/// capability (features/scenes/triggers/dashboards). Distinct from <c>rawVendorPayload</c>, the whole-message audit blob — this is one discrete, addressable field.</summary>
public sealed record CanonicalUnmappedProperty(
    string Key,
    UnmappedPropertyValueType ValueType,
    string? CurrentValue,
    string? DisplayName = null,
    IReadOnlyList<string>? AllowedValues = null,
    bool Writable = false,
    string? Unit = null,
    string? Description = null);
