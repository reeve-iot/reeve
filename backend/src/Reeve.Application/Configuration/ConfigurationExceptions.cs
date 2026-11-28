namespace Reeve.Application.Configuration;

public sealed class FeatureManagedException(string feature)
    : Exception($"The feature '{feature}' is managed by the deployment configuration and cannot be changed here.")
{
    public const string ErrorCode = "feature_managed";

    public string Feature { get; } = feature;
}

public sealed class CapabilitySwitchedOffException(CapabilitySwitch capabilitySwitch, string what)
    : Exception($"{what} The deployment turned this capability off ({capabilitySwitch.Setting} is false) and the setting is read when the host starts.")
{
    public const string ErrorCode = "capability_switched_off";

    public string Capability { get; } = capabilitySwitch.Capability;

    public string Setting { get; } = capabilitySwitch.Setting;
}
