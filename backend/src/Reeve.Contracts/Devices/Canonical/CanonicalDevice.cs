using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Single source of truth for the device-driver model — other representations derive from
/// this, never maintained in parallel. <see cref="UnmappedProperties"/> is the only sanctioned raw/vendor channel. The host
/// accepts only the subtypes defined in this assembly; a state of any other subtype is dropped at ingest.</summary>
public abstract record CanonicalDevice(
    Guid Id,
    string SourceId,
    string FriendlyName,
    DeviceType Type,
    bool Online,
    DateTimeOffset? LastUpdateUtc,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
{
    /// <summary>The canonical capability keys the arriving message itself carried, as opposed to values re-sent from a
    /// driver's cache. Null means unknown. Ingest metadata only: never persisted or sent.</summary>
    [JsonIgnore]
    public IReadOnlySet<string>? ReportedKeys { get; init; }
}
