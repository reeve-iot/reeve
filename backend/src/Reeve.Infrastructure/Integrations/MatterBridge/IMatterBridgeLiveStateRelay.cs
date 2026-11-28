using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeLiveStateRelay
{
    ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default);
    IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null);
}

public sealed record MatterBridgeLiveState(
    Guid LogicalDeviceId,
    Guid SourceId,
    long StateVersion,
    bool Online,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState);
