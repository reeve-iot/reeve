using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeInboundFrameRelay
{
    ValueTask<bool> TryForwardAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default);

    IDisposable Subscribe(Func<SessionEnvelope, CancellationToken, Task> handler);
}
