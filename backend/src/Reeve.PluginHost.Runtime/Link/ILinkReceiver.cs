using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed record LinkCall(PoolRequestContext Context, ReadOnlyMemory<byte> Payload, PoolCallOptions Options);

internal interface ILinkReceiver
{
    Task<EnvelopeOutcome> CallAsync(LinkCall call, CancellationToken cancellationToken);

    void Post(PoolRequestContext context, ReadOnlyMemory<byte> payload);
}
