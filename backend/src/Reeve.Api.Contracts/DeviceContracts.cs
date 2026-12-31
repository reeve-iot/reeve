using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Contracts;

/// <summary>The raw-property write escape hatch for genuinely unmapped, non-catalog vendor properties — forwarded
/// verbatim with no canonical translation or coercion. Prefer <see cref="CanonicalDeviceCommandRequest"/> when mappable.</summary>
public sealed record RawPropertyWriteRequest(IReadOnlyDictionary<string, JsonElement> Properties);

/// <summary>The catalog-inferred canonical command request (no caller-supplied <see cref="CapabilityKind"/> or
/// deviceType). The ONLY device-command surface a custom widget may reach — <see cref="RawPropertyWriteRequest"/> is off-limits to widgets.</summary>
public sealed record CanonicalCommandByValueRequest(IReadOnlyDictionary<string, JsonElement> Values);

/// <summary>The values of a device, as its active source holds them. A report of any other source is sent as
/// <see cref="DeviceSourceStateChangedEvent"/>.</summary>
public sealed record DeviceStateChangedEvent(
    Guid DeviceId,
    JsonElement? State,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    string Freshness,
    string DeviceType = "Unknown",
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null)
{
    /// <summary>The active source, whose values these are. Null means the frame does not name it.</summary>
    public Guid? DeviceSourceId { get; init; }

    /// <summary>Same meaning as <c>TypedDeviceSummaryResponse.Silent</c>. Null means the frame does not say.</summary>
    public bool? Silent { get; init; }

    /// <summary>The canonical values of the source named by <see cref="DeviceSourceId"/>, keyed
    /// against that source's descriptor in <see cref="DeviceDefinitionChangedEvent.Sources"/>. Null means "no value this
    /// frame" — never fall back to <see cref="CanonicalState"/>.</summary>
    public IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? SourceCanonicalState { get; init; }

    /// <summary>The raw payload of the source named by <see cref="DeviceSourceId"/>. Equals <see cref="State"/>.</summary>
    public JsonElement? SourceState { get; init; }
}

/// <summary>The state of one source that is not the active one. It says nothing about the device.
/// <see cref="CanonicalState"/> is keyed against that source's descriptor in
/// <see cref="DeviceDefinitionChangedEvent.Sources"/>, and null means "no typed value in this frame".</summary>
public sealed record DeviceSourceStateChangedEvent(
    Guid DeviceId,
    Guid DeviceSourceId,
    JsonElement? State,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    string Freshness,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null);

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
