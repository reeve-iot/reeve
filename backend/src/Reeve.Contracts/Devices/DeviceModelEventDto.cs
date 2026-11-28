namespace Reeve.Contracts.Devices;

public static class DeviceModelDeltaKinds
{
    public const string ChannelAdded = "channel-added";
    public const string ChannelRemoved = "channel-removed";
    public const string ChannelRenumbered = "channel-renumbered";
    public const string ChannelIdentityChanged = "channel-identity-changed";
    public const string ChannelLabelChanged = "channel-label-changed";
    public const string ChannelControllabilityChanged = "channel-controllability-changed";
    public const string CapabilityAdded = "capability-added";
    public const string CapabilityRemoved = "capability-removed";
    public const string CapabilityKindChanged = "capability-kind-changed";
    public const string CapabilityControllabilityChanged = "capability-controllability-changed";
    public const string CapabilityLabelChanged = "capability-label-changed";
    public const string ValueDomainChanged = "value-domain-changed";
    public const string OptionMetadataChanged = "option-metadata-changed";
    public const string CriticalityChanged = "criticality-changed";
    public const string DeviceTypeChanged = "device-type-changed";
    public const string DeviceTypeAssigned = "device-type-assigned";
    public const string OptionAdded = "option-added";
    public const string OptionRemoved = "option-removed";
    public const string AllowedTokensCleared = "allowed-tokens-cleared";
    public const string AllowedTokensRestricted = "allowed-tokens-restricted";
    public const string Unknown = "unknown";
}

/// <param name="Kind">One of <see cref="DeviceModelDeltaKinds"/>; <c>Key</c> is the stored capability key, as in the renumber map.</param>
/// <param name="Category"><c>Additive</c> or <c>Breaking</c>.</param>
public sealed record DeviceModelDeltaDto(string Kind, string Category, string? Key, int? OldNumber, int? NewNumber);

/// <param name="NewNumber">Null when the old number now carries a different source id and no new number exists.</param>
public sealed record DeviceModelRenumberDto(string CapabilityKey, int OldNumber, int? NewNumber);

/// <param name="Classification"><c>None</c>, <c>Additive</c>, <c>Breaking</c> or <c>Mixed</c>.</param>
/// <param name="Origin">Why the model changed, for example <c>discovery</c> or <c>redescribe</c>.</param>
public sealed record DeviceModelEventDto(Guid Id, Guid DeviceId, Guid SourceId, string Origin, string Classification,
    IReadOnlyList<DeviceModelDeltaDto> Deltas, IReadOnlyList<DeviceModelRenumberDto> RenumberMap,
    DateTimeOffset CreatedAtUtc);
