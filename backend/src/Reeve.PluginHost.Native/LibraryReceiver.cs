using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Native;

internal sealed class LibraryReceiver : ILinkReceiver
{
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<EnvelopeDispatcher> dispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile PoolInstanceHost? instances;

    public Task Stopped => stop.Task;

    public void Open(EnvelopeDispatcher calls, PoolInstanceHost host)
    {
        instances = host;
        dispatcher.SetResult(calls);
    }

    public async Task<EnvelopeOutcome> CallAsync(LinkCall call, CancellationToken cancellationToken)
    {
        var calls = await dispatcher.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => calls.RunAsync(call.Context, call.Payload, call.Options.Deadline, cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    public void Post(PoolRequestContext context, ReadOnlyMemory<byte> payload)
    {
        switch (context.Target)
        {
            case LinkTargets.Feed:
                var (instanceId, frame) = LinkFeeds.Read(context.Meta, payload);
                instances?.HostServicesOf(instanceId)?.Facades.TryGetCreated<PoolStateFeeds>()?.Deliver(frame);
                break;
            case LinkTargets.Stop:
                stop.TrySetResult();
                break;
            default:
                throw new InvalidOperationException($"The library takes no message for {context.Target}.");
        }
    }
}
