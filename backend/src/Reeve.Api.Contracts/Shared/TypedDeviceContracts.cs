using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Contracts;

/// <summary>A logical device at list weight. Over HTTP the device list sends <see cref="Capabilities"/> and
/// <see cref="UnmappedProperties"/> empty and omits null members; the device detail carries both filled.</summary>
public record TypedDeviceSummaryResponse(
    Guid Id,
    string SourceId,
    string FriendlyName,
    string DeviceType,
    string Availability,
    Guid? RoomId,
    string? RoomName,
    Guid? CategoryId,
    string? CategoryKey,
    string? CategoryName,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset? LastSeenAtUtc,
    string Freshness,
    bool IsControllable,
    EffectiveDeviceAccessResponse EffectiveAccess,
    IReadOnlyCollection<UnmappedPropertyResponse> UnmappedProperties,
    IReadOnlyCollection<DeviceCapabilityResponse>? Capabilities = null,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor = null,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null,
    string? PluginTypeId = null,
    string? PluginDisplayName = null)
{
    /// <summary>The source whose values these are; a state frame of another source is not about the device.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActiveSourceId { get; init; }

    /// <summary>Whose position this device reports (phone/car/wearable/tracker); null for ordinary devices.</summary>
    public DeviceLocationSubject? LocationSubject { get; init; }

    /// <summary>True only for a sensor or presence reporter, or a smoke, carbon monoxide or gas detector with its own
    /// window, whose last report is older than a long window (24 h by default), so its last value is not current.
    /// Independent of <see cref="Availability"/>; omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Silent { get; init; }
    public DateTimeOffset? RetiredAtUtc { get; init; }
    public Guid? ReplacedByDeviceId { get; init; }
    public string? ReplacedByFriendlyName { get; init; }
    public bool ReplacementRemoved { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BasicTilePreferencesDto? BasicTilePreferences { get; init; }

    /// <summary>True when the household keeps this device out of the room and home average temperature; omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludeFromAverageTemperature { get; init; }

    /// <summary>The newest recorded press or scene event of a button or scene device, dial rotations left out; null for
    /// any other device and for one that has never been pressed. Momentary events carry no canonical state, so this is
    /// the only way a list reads them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeviceLastEventResponse? LastEvent { get; init; }

    /// <summary>The newest recorded dial rotation of a scene controller; null when no dial has been turned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeviceLastRotationResponse? LastRotation { get; init; }
}

/// <summary>When a button or scene device was last pressed and which button, when the producer named one.</summary>
public sealed record DeviceLastEventResponse(DateTimeOffset OccurredAtUtc, int? ButtonIndex);

/// <summary>When a dial was last turned, which one and how far, positive clockwise.</summary>
public sealed record DeviceLastRotationResponse(DateTimeOffset OccurredAtUtc, int? ButtonIndex, int? Steps);

public record TypedDeviceDetailResponse(
    Guid Id,
    string SourceId,
    string FriendlyName,
    string DeviceType,
    string Availability,
    Guid? RoomId,
    string? RoomName,
    Guid? CategoryId,
    string? CategoryKey,
    string? CategoryName,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset? LastSeenAtUtc,
    string Freshness,
    JsonElement? State,
    bool IsControllable,
    IReadOnlyCollection<DeviceCapabilityResponse> Capabilities,
    EffectiveDeviceAccessResponse EffectiveAccess,
    IReadOnlyCollection<UnmappedPropertyResponse> UnmappedProperties,
    IReadOnlyCollection<DeviceCommandLogResponse> RecentCommands,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor = null,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null,
    string? PluginTypeId = null,
    string? PluginDisplayName = null)
{
    /// <summary>The source whose values these are; a state frame of another source is not about the device.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActiveSourceId { get; init; }

    /// <summary>Whose position this device reports; null for ordinary devices.</summary>
    public DeviceLocationSubject? LocationSubject { get; init; }

    /// <summary>True only for a sensor or presence reporter, or a smoke, carbon monoxide or gas detector with its own
    /// window, whose last report is older than a long window (24 h by default), so its last value is not current.
    /// Independent of <see cref="Availability"/>; omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Silent { get; init; }

    /// <summary>The operator's own freshness window for this device in seconds, or null when none is set.</summary>
    public int? FreshnessTtlSecondsOverride { get; init; }

    /// <summary>The window actually in force — the override when set, else the one this device type resolves to.
    /// Sent so an editor can show the value currently deciding the label instead of guessing the default.</summary>
    public int? FreshnessTtlSecondsEffective { get; init; }
    public DateTimeOffset? RetiredAtUtc { get; init; }
    public Guid? ReplacedByDeviceId { get; init; }
    public string? ReplacedByFriendlyName { get; init; }
    public bool ReplacementRemoved { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BasicTilePreferencesDto? BasicTilePreferences { get; init; }

    /// <summary>True when the household keeps this device out of the room and home average temperature; omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludeFromAverageTemperature { get; init; }
}

public sealed record UnmappedPropertyResponse(
    string Key,
    string DisplayName,
    string ValueType,
    object? CurrentValue,
    IReadOnlyCollection<string>? AllowedValues,
    double? MinValue,
    double? MaxValue,
    bool IsReadOnly,
    string? Unit,
    string? Description);
