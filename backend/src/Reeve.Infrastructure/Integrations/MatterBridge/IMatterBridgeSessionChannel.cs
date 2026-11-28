using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeSessionChannel
{
    ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default);

    ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default);
}
