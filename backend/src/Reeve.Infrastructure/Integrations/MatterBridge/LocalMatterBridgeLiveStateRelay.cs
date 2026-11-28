namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class LocalMatterBridgeLiveStateRelay : IMatterBridgeLiveStateRelay
{
    public ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default) => ValueTask.FromResult(false);
    public IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) => EmptyDisposable.Instance;

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }
}
