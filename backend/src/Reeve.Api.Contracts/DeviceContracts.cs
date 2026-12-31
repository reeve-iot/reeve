using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Contracts;

/// <summary>The raw-property write escape hatch for genuinely unmapped, non-catalog vendor properties — forwarded
/// verbatim with no canonical translation or coercion. Prefer <see cref="CanonicalDeviceCommandRequest"/> when mappable.</summary>
public sealed record RawPropertyWriteRequest(IReadOnlyDictionary<string, JsonElement> Properties);

/// <summary>The catalog-inferred canonical command request (no caller-supplied <see cref="CapabilityKind"/> or
/// deviceType). The ONLY device-command surface a custom widget may reach — <see cref="RawPropertyWriteRequest"/> is off-limits to widgets.</summary>
public sealed record CanonicalCommandByValueRequest(IReadOnlyDictionary<string, JsonElement> Values);

public sealed record DeviceStateChangedEvent(
    Guid DeviceId,
    JsonElement? State,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    string Freshness,
    string DeviceType = "Unknown",
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null)
{
    /// <summary>Which physical device produced this state.</summary>
    public Guid? DeviceSourceId { get; init; }

    /// <summary>Same meaning as <c>TypedDeviceSummaryResponse.Silent</c>. Null means the frame does not say.</summary>
    public bool? Silent { get; init; }

    /// <summary>The <b>reporting</b> source's canonical values (the source named by <see cref="DeviceSourceId"/>), keyed
    /// against that source's descriptor in <see cref="DeviceDefinitionChangedEvent.Sources"/>. Null means "no value this
    /// frame" — never fall back to <see cref="CanonicalState"/>.</summary>
    public IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? SourceCanonicalState { get; init; }

    /// <summary>The <b>reporting</b> source's raw payload. Equals <see cref="State"/> on a state-update publish,
    /// but not on a descriptor-re-declaration publish — read this one so both paths look the same to consumers.</summary>
    public JsonElement? SourceState { get; init; }
}

/// <summary>The definition of a device and of each of its sources, sent when it changes. It is complete: a null descriptor
/// means the device or the source has none.</summary>
public sealed record DeviceDefinitionChangedEvent(
    Guid DeviceId,
    string DeviceType,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor,
    IReadOnlyList<DeviceSourceDefinition> Sources);

public sealed record DeviceSourceDefinition(
    Guid DeviceSourceId,
    string DeviceType,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor);

public sealed record DeviceAvailabilityChangedEvent(
    Guid DeviceId,
    string Availability,
    DateTimeOffset UpdatedAtUtc);

public sealed record DeviceCommandStatusChangedEvent(
    Guid DeviceId,
    Guid CommandLogId,
    string CommandName,
    string Status,
    string? FailureReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc)
{
    public string? RequestedBy { get; init; }
}
