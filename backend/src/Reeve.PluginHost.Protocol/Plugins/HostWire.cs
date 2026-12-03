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

public sealed record DeviceEventRequest(
    Guid InstanceId,
    string Kind,
    string DeviceSourceId,
    TypedDiscoveredDevice? Device,
    string? StateJson,
    PoolCanonicalState? CanonicalState,
    string? RawPayload,
    CapabilityAvailabilityDescriptor? Descriptor,
    bool? Online,
    DeviceEventOccurredEvent? Event,
    DateTimeOffset? ObservedAtUtc)
{
    public const string Discovered = "discovered";
    public const string Removed = "removed";
    public const string RawState = "raw-state";
    public const string State = "state";
    public const string Capabilities = "capabilities";
    public const string Availability = "availability";
    public const string Occurred = "occurred";

    public static DeviceEventRequest Create(
        Guid instanceId,
        string kind,
        string deviceSourceId,
        TypedDiscoveredDevice? device = null,
        string? stateJson = null,
        PoolCanonicalState? canonicalState = null,
        string? rawPayload = null,
        CapabilityAvailabilityDescriptor? descriptor = null,
        bool? online = null,
        DeviceEventOccurredEvent? @event = null,
        DateTimeOffset? observedAtUtc = null) =>
        new(instanceId, kind, deviceSourceId, device, stateJson, canonicalState, rawPayload, descriptor, online, @event, observedAtUtc);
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
