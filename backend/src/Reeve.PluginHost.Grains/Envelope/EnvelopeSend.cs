using Orleans.Runtime;
using Orleans.Runtime.Messaging;

namespace Reeve.PluginHost.Grains.Envelope;

public static class EnvelopeSend
{
    public static async Task<CallResult> RunAsync(Func<CancellationToken, Task<CallResult>> send, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(deadline ?? Timeout.InfiniteTimeSpan, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            return await send(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CallResult.Unconfirmed();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Classify(exception);
        }
    }

    public static CallResult Classify(Exception exception) => exception switch
    {
        OrleansMessageRejectionException or GatewayTooBusyException or ConnectionFailedException => new CallResult.Unreachable(),
        _ => new CallResult.Unconfirmed(),
    };
}
