using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Contracts;

public sealed record DeviceCapabilityResponse(
    string CapabilityKey,
    string DisplayName,
    string? FriendlyName,
    bool IsControllable,
    string? Unit,
    IReadOnlyCollection<string>? AllowedValues);

/// <summary>The raw-property write escape hatch for genuinely unmapped, non-catalog vendor properties — forwarded
/// verbatim with no canonical translation or coercion. Prefer <see cref="CanonicalDeviceCommandRequest"/> when mappable.</summary>
public sealed record RawPropertyWriteRequest(IReadOnlyDictionary<string, JsonElement> Properties);

/// <summary>The catalog-inferred canonical command request (no caller-supplied <see cref="CapabilityKind"/> or
/// deviceType). The ONLY device-command surface a custom widget may reach — <see cref="RawPropertyWriteRequest"/> is off-limits to widgets.</summary>
public sealed record CanonicalCommandByValueRequest(IReadOnlyDictionary<string, JsonElement> Values);

/// <summary>A dispatched command's log entry. <c>Status</c> "Failed" means the plugin reported it was not carried out
/// (<c>FailureReason</c> says why), never a success; the HTTP command endpoints answer it 502 instead of this body.</summary>
public sealed record DeviceCommandResponse(
    Guid CommandLogId,
    Guid DeviceId,
    string CommandName,
    string Status,
    string? FailureReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record DeviceCommandLogResponse(
    Guid Id,
    string CommandName,
    string Status,
    string? PayloadJson,
    string? FailureReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record DeviceTelemetrySampleResponse(
    Guid Id,
    DateTimeOffset RecordedAtUtc,
    string MetricName,
    double? NumericValue,
    string? TextValue,
    bool? BoolValue,
    string? Unit,
    string? Quality);

public sealed record DeviceStateEventResponse(
    Guid Id,
    DateTimeOffset OccurredAtUtc,
    string StateProperty,
    string? PreviousValue,
    string? NewValue,
    string EventSource);

public sealed record DeviceHistoryResponse(
    Guid DeviceId,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyCollection<DeviceTelemetrySampleResponse> Telemetry,
    IReadOnlyCollection<DeviceStateEventResponse> StateEvents);

public sealed record DeviceStateChangedEvent(
    Guid DeviceId,
    JsonElement? State,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    string Freshness,
    string DeviceType = "Unknown",
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor = null,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null)
{
    /// <summary>Which physical device produced this state.</summary>
    public Guid? DeviceSourceId { get; init; }

    /// <summary>Same meaning as <c>TypedDeviceSummaryResponse.Silent</c>. Null means the frame does not say.</summary>
    public bool? Silent { get; init; }

    /// <summary>The <b>reporting</b> source's descriptor (named by <see cref="DeviceSourceId"/>), not the active
    /// source. Null means "no value this frame" — never fall back to <see cref="AvailabilityDescriptor"/>.</summary>
    public CapabilityAvailabilityDescriptor? SourceAvailabilityDescriptor { get; init; }

    /// <summary>The <b>reporting</b> source's canonical values, keyed against <see cref="SourceAvailabilityDescriptor"/>.
    /// Same "null means no value this frame, never fall back to <see cref="CanonicalState"/>" rule.</summary>
    public IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? SourceCanonicalState { get; init; }

    /// <summary>The <b>reporting</b> source's raw payload. Equals <see cref="State"/> on a state-update publish,
    /// but not on a descriptor-re-declaration publish — read this one so both paths look the same to consumers.</summary>
    public JsonElement? SourceState { get; init; }
}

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
    DateTimeOffset? CompletedAtUtc);

public sealed class DeviceHistoryQuery
{
    public string? MetricName { get; init; }

    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public int Limit { get; init; } = 200;
}
