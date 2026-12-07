using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices;

public sealed record LogicalDeviceDto(
    Guid Id,
    string DeviceType,
    string FriendlyName,
    Guid? RoomId,
    FailoverPolicy FailoverPolicy,
    Guid? ActiveSourceId,
    IReadOnlyList<DeviceSourceDto> Sources,
    DateTimeOffset UpdatedAtUtc)
{
    public DateTimeOffset? RetiredAtUtc { get; init; }
    public Guid? ReplacedByDeviceId { get; init; }
    public string? ReplacedByFriendlyName { get; init; }
    /// <summary>True when the replacement no longer exists; false also when it exists but the caller may not view it.</summary>
    public bool ReplacementRemoved { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BasicTilePreferencesDto? BasicTilePreferences { get; init; }

    /// <summary>True when the household keeps this device out of the room and home average temperature; omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludeFromAverageTemperature { get; init; }
}

/// <summary>One plugin's note on removing a device source, in the plugin's own words and attributed to it.</summary>
public sealed record SourceRemovalNoticeDto(string PluginDisplayName, string Notice);
