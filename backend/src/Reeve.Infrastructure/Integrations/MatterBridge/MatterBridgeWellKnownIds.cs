namespace Reeve.Infrastructure.Integrations.MatterBridge;

public static class MatterBridgeWellKnownIds
{
    public static readonly Guid MatterBridge = new("a1b2c3d4-0003-4e5f-8a9b-000000000003");

    public const string DisplayName = "Matter bridge";

    public const string SettingsKey = "matter-bridge";

    internal const string CommissioningProjectionKey = "lastCommissioningState";

    internal const string FabricListProjectionKey = "lastFabricList";

    public const string ExportedNameKey = DeviceExposureMetadataKeys.HostKeyPrefix + "Name";

    public const string OnOffKindKey = DeviceExposureMetadataKeys.HostKeyPrefix + "OnOffKind";

    public const string AppliedAutoOnOffKindKey = DeviceExposureMetadataKeys.HostKeyPrefix + "AppliedAutoOnOffKind";

    public const string MediaStreamPath = "/media/matter-bridge/stream";

    public const string AdapterType = "matter-bridge";

    public const string ApplicationTypeId = "matter-bridge";

    public const string WorkloadId = "matter-bridge";
}
