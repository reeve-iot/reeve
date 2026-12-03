using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class LogWireLimits
{
    public const int MaxTextLength = 4096;
    public const int MaxEventNameLength = 256;
}

public sealed record LogEntry(int Level, int EventId, string? EventName, string Message, string? Exception);

public sealed record LogBatch(Guid InstanceId, IReadOnlyList<LogEntry> Entries, int Dropped);

public sealed record AuditRequest(
    Guid InstanceId,
    string Action,
    string EntityType,
    Guid? EntityId,
    Guid? ActorUserId,
    JsonElement? Metadata);

public sealed record PoolCanonicalState(DeviceType Type, JsonElement State, IReadOnlyList<string>? ReportedKeys);

public sealed record DeviceEventRequest(Guid InstanceId, string Kind, string DeviceSourceId)
{
    public const string Discovered = "discovered";
    public const string Removed = "removed";
    public const string RawState = "raw-state";
    public const string State = "state";
    public const string Capabilities = "capabilities";
    public const string Availability = "availability";
    public const string Occurred = "occurred";

    public TypedDiscoveredDevice? Device { get; init; }
    public string? StateJson { get; init; }
    public PoolCanonicalState? CanonicalState { get; init; }
    public string? RawPayload { get; init; }
    public CapabilityAvailabilityDescriptor? Descriptor { get; init; }
    public bool? Online { get; init; }
    public DeviceEventOccurredEvent? Event { get; init; }
    public DateTimeOffset? ObservedAtUtc { get; init; }
}

public sealed record RaiseIssueRequest(
    Guid InstanceId,
    string Code,
    IssueSeverity Severity,
    string Message,
    string? FixHint,
    string? RepairFlowId,
    IReadOnlyDictionary<string, JsonElement>? Metadata,
    string? Subject,
    string? DocsUrl);

public sealed record ClearIssueRequest(Guid InstanceId, string Code, string? Subject);

public sealed record ProtectRequest(Guid InstanceId, byte[] Data);

public sealed record ProtectResponse(byte[] Data);
