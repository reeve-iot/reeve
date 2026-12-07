namespace Reeve.Contracts.Devices;

public sealed record DeviceSourceDto(
    Guid Id,
    Guid PluginInstanceId,
    string? PluginTypeId,
    string? PluginDisplayName,
    string ExternalId,
    string DeviceType,
    string? FirmwareVersion,
    SourceHealth Health,
    DateTimeOffset LastSeenAtUtc,
    int Priority,
    IReadOnlyList<DeviceCapabilityDto> Capabilities,
    DateTimeOffset? LastHeardAtUtc = null)
{
    /// <summary>The provider-reported name; null until a discovery reports one.</summary>
    public string? ReportedName { get; init; }

    /// <summary>The user's name override for this source; null when unset.</summary>
    public string? FriendlyName { get; init; }

    /// <summary>What a client shows: override, else reported, else <see cref="ExternalId"/>.</summary>
    public string DisplayName => FriendlyName ?? ReportedName ?? ExternalId;
}
