using Orleans.Runtime;
using Orleans.Runtime.Messaging;

namespace Reeve.PluginHost.Grains.Envelope;

public readonly record struct EnvelopeCall(Task<CallResult> Result, Task Settled);

public static class EnvelopeSend
{
    public static Task<CallResult> RunAsync(Func<CancellationToken, Task<CallResult>> send, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, CancellationToken lost = default) =>
        Start(send, deadline, clock, cancellationToken, lost).Result;

    public static EnvelopeCall Start(Func<CancellationToken, Task<CallResult>> send, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, CancellationToken lost = default)
    {
        var expiry = new CancellationTokenSource(deadline ?? Timeout.InfiniteTimeSpan, clock);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var unbounded = deadline is null ? lost.Register(linked.Cancel) : default;
        var bound = linked.Token;
        var sent = SendAsync(send, bound);
        var settled = sent.ContinueWith(
            _ =>
            {
                unbounded.Dispose();
                linked.Dispose();
                expiry.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new EnvelopeCall(AwaitAsync(sent, bound, cancellationToken), settled);
    }

    public static CallResult Classify(Exception exception) => exception switch
    {
        OrleansMessageRejectionException or GatewayTooBusyException or ConnectionFailedException => new CallResult.Unreachable(),
        _ => new CallResult.Unconfirmed(),
    };

    private static async Task<CallResult> SendAsync(Func<CancellationToken, Task<CallResult>> send, CancellationToken token)
    {
        try
        {
            return await send(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Classify(exception);
        }
    }

    private static async Task<CallResult> AwaitAsync(Task<CallResult> sent, CancellationToken bound, CancellationToken caller)
    {
        try
        {
            return await sent.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new CallResult.Unconfirmed();
        }
    }
}
