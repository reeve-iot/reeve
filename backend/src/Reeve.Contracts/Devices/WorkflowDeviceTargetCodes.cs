namespace Reeve.Contracts.Devices;

/// <summary>The codes a workflow node or start reports when a device or property target does not hold: a validator's
/// finding, or the <c>_error.code</c> of a node that failed on its target. None is a device-model finding code.</summary>
public static class WorkflowDeviceTargetCodes
{
    public const string DeviceNotFound = "device.not-found";
    public const string DeviceOffline = "device.offline";
    public const string DeviceTypeMismatch = "device.type-mismatch";
    public const string DeviceTypeUnknown = "device.type-unknown";
    public const string PropertyTargetMalformed = "property.target-malformed";
    public const string PropertyKeyNotInCatalogue = "property.key-not-in-catalogue";
    public const string PropertyTypeMismatch = "property.type-mismatch";
}
