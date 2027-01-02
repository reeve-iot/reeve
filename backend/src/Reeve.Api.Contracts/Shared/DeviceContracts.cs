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
    DateTimeOffset? CompletedAtUtc)
{
    public string? RequestedBy { get; init; }
}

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

public sealed class DeviceHistoryQuery
{
    public string? MetricName { get; init; }

    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public int Limit { get; init; } = 200;

    public bool IncludeTelemetry { get; init; } = true;
}
