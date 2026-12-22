namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed record MatterBridgeButtonPress(
    Guid LogicalDeviceId,
    int ButtonIndex,
    DateTimeOffset OccurredAtUtc,
    string DedupKey,
    Guid OriginProcessId);
