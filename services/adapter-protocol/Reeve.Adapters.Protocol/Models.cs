using System.Text.Json.Serialization;

namespace Reeve.Adapters.Protocol;

public static class ProtocolConstants
{
    public const string Version = "1";

    public static bool IsCompatible(string? remoteVersion)
    {
        return remoteVersion == Version;
    }
}

public enum AdapterStatus
{
    Online,
    Offline,
    Degraded,
    PermissionDenied
}

public record AdapterHealthMessage(
    string AdapterType,
    string InstanceId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AdapterStatus>))] AdapterStatus Status,
    string Version,
    string[] Capabilities,
    string? LastErrorMessage = null,
    DateTimeOffset? Timestamp = null,
    IDictionary<string, string>? Metadata = null
);

public record DiscoveredDeviceMessage(
    string ExternalId,
    string Vendor,
    string? ProductId = null,
    string? Model = null,
    string? FriendlyName = null,
    string[]? Capabilities = null,
    IDictionary<string, object>? Metadata = null
);

public record DeviceStateMessage(
    string ExternalId,
    IDictionary<string, object> Telemetry,
    int? SignalQuality = null,
    DateTimeOffset? Timestamp = null,
    long? SequenceNumber = null
);

public record AdapterCommand(
    string CommandKind,
    Guid CorrelationId,
    string? PayloadJson = null,
    DateTimeOffset? ExpiresAtUtc = null
);

public record AdapterCommandResponse(
    Guid CorrelationId,
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? PayloadJson = null,
    double? DurationMs = null
);

public record AdapterEnvelope<T>(
    T Payload,
    string? TraceParent = null,
    string? TraceState = null
);

public record GattWriteCommand(
    string ExternalId,
    string Profile,
    string Action,
    IDictionary<string, object>? Parameters = null,
    Guid CorrelationId = default
);

public record GattWriteResponse(
    Guid CorrelationId,
    bool Success,
    string? Error = null,
    double? DurationMs = null,
    bool Retryable = false
);

public record GattReadCommand(
    string ExternalId,
    string ServiceUuid,
    string CharacteristicUuid,
    Guid CorrelationId = default
);

public record GattReadResponse(
    Guid CorrelationId,
    bool Success,
    byte[]? Value = null,
    string? Error = null,
    double? DurationMs = null
);
