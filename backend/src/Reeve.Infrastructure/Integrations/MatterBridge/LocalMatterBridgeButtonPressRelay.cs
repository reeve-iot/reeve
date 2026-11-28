namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class LocalMatterBridgeButtonPressRelay : IMatterBridgeButtonPressRelay
{
    public ValueTask<bool> TryPublishAsync(MatterBridgeButtonPress press, CancellationToken ct = default) => ValueTask.FromResult(false);
    public IDisposable Subscribe(Func<MatterBridgeButtonPress, CancellationToken, Task> handler) => EmptyDisposable.Instance;

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }
}
