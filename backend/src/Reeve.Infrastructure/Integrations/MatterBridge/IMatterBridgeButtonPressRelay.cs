namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeButtonPressRelay
{
    ValueTask<bool> TryPublishAsync(MatterBridgeButtonPress press, CancellationToken ct = default);

    IDisposable Subscribe(Func<MatterBridgeButtonPress, CancellationToken, Task> handler);
}

public sealed record MatterBridgeButtonPress(
    Guid LogicalDeviceId,
    int ButtonIndex,
    DateTimeOffset OccurredAtUtc,
    string DedupKey,
    Guid OriginProcessId);
