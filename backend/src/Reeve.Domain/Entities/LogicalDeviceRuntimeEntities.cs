using System.Text.Json;

namespace Reeve.Domain.Entities;

public enum DeviceAvailability
{
    Unknown = 0,
    Online = 1,
    Offline = 2,
    Orphaned = 3
}

public sealed class DeviceCapability
{
    private DeviceCapability()
    {
    }

    public DeviceCapability(Guid id, Guid logicalDeviceId, string capabilityKey, string displayName, bool isControllable, string? unit, string? allowedValuesJson = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Capability id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        CapabilityKey = NormalizeRequired(capabilityKey, nameof(capabilityKey));
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        IsControllable = isControllable;
        Unit = NormalizeOptional(unit);
        AllowedValuesJson = NormalizeOptional(allowedValuesJson);
    }

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public string CapabilityKey { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string? FriendlyName { get; private set; }

    public bool IsControllable { get; private set; }

    public string? Unit { get; private set; }

    public string? AllowedValuesJson { get; private set; }

    public void SetFriendlyName(string? friendlyName)
    {
        FriendlyName = NormalizeOptional(friendlyName);
    }

    public void UpdateMetadata(string displayName, bool isControllable, string? unit, string? allowedValuesJson = null)
    {
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        IsControllable = isControllable;
        Unit = NormalizeOptional(unit);
        AllowedValuesJson = NormalizeOptional(allowedValuesJson);
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class DeviceChannelLabel
{
    private DeviceChannelLabel()
    {
    }

    public DeviceChannelLabel(Guid id, Guid logicalDeviceId, string capabilityKey, int channelIndex, string friendlyName)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Channel label id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        CapabilityKey = NormalizeRequired(capabilityKey, nameof(capabilityKey));
        ChannelIndex = channelIndex;
        FriendlyName = NormalizeRequired(friendlyName, nameof(friendlyName));
    }

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public string CapabilityKey { get; private set; } = null!;

    public int ChannelIndex { get; private set; }

    public string FriendlyName { get; private set; } = null!;

    public void SetFriendlyName(string friendlyName)
    {
        FriendlyName = NormalizeRequired(friendlyName, nameof(friendlyName));
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class DeviceAreaLabel
{
    public const int MaxAreaIdLength = 200;

    public const int MaxLabelLength = 200;

    private DeviceAreaLabel()
    {
    }

    public DeviceAreaLabel(Guid logicalDeviceId, string areaId, string label)
    {
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        AreaId = ValidateAreaId(areaId, nameof(areaId));
        Label = Normalize(label, MaxLabelLength, nameof(label));
    }

    public Guid LogicalDeviceId { get; private set; }

    public string AreaId { get; private set; } = null!;

    public string Label { get; private set; } = null!;

    public void SetLabel(string label)
    {
        Label = Normalize(label, MaxLabelLength, nameof(label));
    }

    public static string ValidateAreaId(string areaId, string paramName)
    {
        if (string.IsNullOrWhiteSpace(areaId) || areaId.Length > MaxAreaIdLength || areaId.Any(char.IsControl))
        {
            throw new ArgumentException($"Area id must be 1 to {MaxAreaIdLength} characters with no control characters.", paramName);
        }

        return areaId;
    }

    public static string Normalize(string value, int maxLength, string paramName)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"Value must be 1 to {maxLength} characters with no control characters.", paramName);
        }

        return trimmed;
    }
}

public sealed class DeviceCurrentState
{
    private DeviceCurrentState()
    {
    }

    public DeviceCurrentState(Guid deviceSourceId, JsonDocument? rawPayloadJson, DateTimeOffset capturedAtUtc, DateTimeOffset lastSeenAtUtc, JsonDocument? typedStateJson = null, JsonDocument? capabilityDescriptorJson = null, DateTimeOffset? sourceObservedAtUtc = null)
    {
        DeviceSourceId = deviceSourceId == Guid.Empty ? throw new ArgumentException("Device source id is required.", nameof(deviceSourceId)) : deviceSourceId;
        RawPayloadJson = rawPayloadJson;
        TypedStateJson = typedStateJson;
        CapabilityDescriptorJson = capabilityDescriptorJson;
        CapturedAtUtc = capturedAtUtc;
        LastSeenAtUtc = lastSeenAtUtc;
        SourceObservedAtUtc = sourceObservedAtUtc;
    }

    public Guid DeviceSourceId { get; private set; }

    public DeviceSource DeviceSource { get; private set; } = null!;

    public JsonDocument? RawPayloadJson { get; private set; }

    public JsonDocument? TypedStateJson { get; private set; }

    public JsonDocument? CapabilityDescriptorJson { get; private set; }

    public DateTimeOffset CapturedAtUtc { get; private set; }

    public DateTimeOffset LastSeenAtUtc { get; private set; }

    public DateTimeOffset? SourceObservedAtUtc { get; private set; }

    public long StateVersion { get; private set; }

    public void Update(JsonDocument? rawPayloadJson, DateTimeOffset capturedAtUtc, DateTimeOffset lastSeenAtUtc, JsonDocument? typedStateJson = null, DateTimeOffset? sourceObservedAtUtc = null)
    {
        if (!ReferenceEquals(RawPayloadJson, rawPayloadJson))
        {
            RawPayloadJson?.Dispose();
        }

        if (!ReferenceEquals(TypedStateJson, typedStateJson))
        {
            TypedStateJson?.Dispose();
        }

        RawPayloadJson = rawPayloadJson;
        TypedStateJson = typedStateJson;
        CapturedAtUtc = capturedAtUtc;
        LastSeenAtUtc = lastSeenAtUtc;
        SourceObservedAtUtc = sourceObservedAtUtc;
    }

    internal void Show(
        JsonDocument? rawPayloadJson, JsonDocument? typedStateJson, DateTimeOffset capturedAtUtc,
        DateTimeOffset? sourceObservedAtUtc, long stateVersion)
    {
        RawPayloadJson = rawPayloadJson;
        TypedStateJson = typedStateJson;
        CapturedAtUtc = capturedAtUtc;
        SourceObservedAtUtc = sourceObservedAtUtc;
        StateVersion = stateVersion;
        if (capturedAtUtc > LastSeenAtUtc)
        {
            LastSeenAtUtc = capturedAtUtc;
        }
    }

    public void MarkSeen(DateTimeOffset seenAtUtc) => LastSeenAtUtc = seenAtUtc;

    public void UpdateCapabilityDescriptor(JsonDocument? capabilityDescriptorJson, DateTimeOffset lastSeenAtUtc)
    {
        if (!ReferenceEquals(CapabilityDescriptorJson, capabilityDescriptorJson))
        {
            CapabilityDescriptorJson?.Dispose();
        }

        CapabilityDescriptorJson = capabilityDescriptorJson;
        LastSeenAtUtc = lastSeenAtUtc;
    }
}

public sealed class DeviceCommandLog
{
    public const int MaxFailureReasonLength = 500;

    public const string InterruptedReason = "The command was interrupted; its outcome is unknown.";

    private DeviceCommandLog()
    {
    }

    public DeviceCommandLog(Guid id, Guid logicalDeviceId, Guid? requestedByUserId, string commandName, string? payloadJson, CommandExecutionStatus status, DateTimeOffset createdAtUtc, Guid? deviceSourceId = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Command log id is required.", nameof(id)) : id;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        DeviceSourceId = deviceSourceId;
        RequestedByUserId = requestedByUserId;
        CommandName = NormalizeRequired(commandName, nameof(commandName));
        PayloadJson = NormalizeOptional(payloadJson);
        Status = status;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid LogicalDeviceId { get; private set; }

    public Guid? DeviceSourceId { get; private set; }

    public LogicalDevice LogicalDevice { get; private set; } = null!;

    public Guid? RequestedByUserId { get; private set; }

    public string CommandName { get; private set; } = null!;

    public string? PayloadJson { get; private set; }

    public CommandExecutionStatus Status { get; private set; }

    public string? FailureReason { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? CompletedAtUtc { get; private set; }

    public void Complete(CommandExecutionStatus status, DateTimeOffset completedAtUtc, string? failureReason)
    {
        Status = status;
        CompletedAtUtc = completedAtUtc;
        FailureReason = NormalizeOptional(failureReason) is { } reason ? BoundedText.Cap(reason, MaxFailureReasonLength) : null;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
