using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed record MatterBridgeLiveState(
    Guid LogicalDeviceId,
    Guid SourceId,
    long StateVersion,
    bool Online,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState);
