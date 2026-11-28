namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed record MatterBridgeOptions(
    bool Enabled = false,
    string InstanceId = "matter-bridge-1",
    Guid? BridgeIdentityId = null,
    int VendorId = 0xFFF1,
    int ProductId = 0x8001,
    string? FabricLabel = null,
    bool ExposeCoordinators = false,
    int CommandTimeoutMs = 3000,
    int MediaTicketLifetimeSeconds = 120);
