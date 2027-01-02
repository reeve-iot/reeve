namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed record MatterBridgeOptions(
    bool Enabled = false,
    string InstanceId = "matter-bridge-1",
    Guid? BridgeIdentityId = null,
    bool ExposeCoordinators = false,
    int MediaTicketLifetimeSeconds = 120)
{
    public const string ConfigSettingKey = "config";
}
