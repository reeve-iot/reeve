using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeSessionInbound
{
    Guid BridgeInstanceId { get; }

    ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default);

    void OnBridgeSessionOpened();
}
