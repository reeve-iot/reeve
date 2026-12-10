using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeLinkSender(IMatterBridgeSessionChannel sessionChannel)
{
    private Action<string, object?>? publishObserverForTest;

    internal bool ObservedForTest => publishObserverForTest is not null;

    internal void SetPublishObserverForTest(Action<string, object?> observer) => publishObserverForTest = observer;

    internal async Task<bool> SendCommandAsync<T>(string commandKind, SessionEnvelope command, T payload, CancellationToken ct)
    {
        publishObserverForTest?.Invoke(commandKind, payload);

        return await sessionChannel.SendCommandAsync(command, ct).ConfigureAwait(false);
    }

    internal async Task SendRequiredCommandAsync<T>(string commandKind, SessionEnvelope command, T payload, CancellationToken ct)
    {
        publishObserverForTest?.Invoke(commandKind, payload);

        if (!await sessionChannel.SendCommandAsync(command, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The Matter bridge has no live session.");
        }
    }
}
