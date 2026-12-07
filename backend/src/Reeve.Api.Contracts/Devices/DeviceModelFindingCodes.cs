namespace Reeve.Contracts.Devices;

public static class DeviceModelFindingCodes
{
    public const string ChannelMissing = "device.channel.missing";
    public const string ChannelRenumbered = "device.channel.renumbered";
    public const string CapabilityMissing = "device.capability.missing";
    public const string CapabilityKindChanged = "device.capability.kind-changed";
    public const string CapabilityValueDomainChanged = "device.capability.value-domain-changed";
    public const string CapabilityControllabilityLost = "device.capability.controllability-lost";
    public const string TargetUnsupportedBySource = "device.target.unsupported-by-source";
    public const string ChannelLabelsOrphaned = "device.channel.labels-orphaned";
    public const string DeviceReplaced = "device.replaced";
    public const string AutomationBlockedByDeviceModel = "automation.blocked.device-model";
}
