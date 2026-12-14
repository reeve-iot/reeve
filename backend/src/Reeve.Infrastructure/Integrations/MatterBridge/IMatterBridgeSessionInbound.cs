using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeSessionInbound
{
    ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default);

    void OnBridgeSessionOpened();
}
