using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Tests.Shared;

internal sealed class InertMatterBridgeLiveStateRelay : IMatterBridgeLiveStateRelay
{
    public ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default) => ValueTask.FromResult(false);

    public IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) => InertSubscription.Instance;
}

internal sealed class InertMatterBridgeButtonPressRelay : IMatterBridgeButtonPressRelay
{
    public ValueTask<bool> TryPublishAsync(MatterBridgeButtonPress press, CancellationToken ct = default) => ValueTask.FromResult(false);

    public IDisposable Subscribe(Func<MatterBridgeButtonPress, CancellationToken, Task> handler) => InertSubscription.Instance;
}

internal sealed class InertSubscription : IDisposable
{
    public static readonly InertSubscription Instance = new();

    public void Dispose()
    {
    }
}
