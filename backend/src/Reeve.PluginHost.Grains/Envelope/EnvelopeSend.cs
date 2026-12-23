using Orleans.Runtime;
using Orleans.Runtime.Messaging;

namespace Reeve.PluginHost.Grains.Envelope;

public enum LossReach
{
    UnboundedCalls,
    EveryCall,
}

public readonly record struct EnvelopeCall(Task<CallResult> Result, Task Settled);

public static class EnvelopeSend
{
    public static readonly TimeSpan LateAnswer = TimeSpan.FromSeconds(5);

    public static Task<CallResult> RunAsync(Func<CancellationToken, Task<CallResult>> send, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, CancellationToken lost = default) =>
        Start(send, deadline, clock, cancellationToken, lost).Result;

    public static EnvelopeCall Start(Func<CancellationToken, Task<CallResult>> send, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, CancellationToken lost = default, LossReach reach = LossReach.UnboundedCalls)
    {
        var expiry = new CancellationTokenSource(deadline ?? Timeout.InfiniteTimeSpan, clock);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = reach switch
        {
            LossReach.UnboundedCalls => deadline is null,
            LossReach.EveryCall => true,
            _ => throw new InvalidOperationException($"The loss reach {reach} is not a known case."),
        };
        var unbounded = cut
            ? lost.Register(() =>
            {
                linked.Cancel();
                released.TrySetResult();
            })
            : default;
        var late = deadline is { } limit ? new CancellationTokenSource(limit + LateAnswer, clock) : null;
        late?.Token.Register(() => released.TrySetResult());
        var bound = linked.Token;
        var sent = SendAsync(send, bound);
        var finished = sent.ContinueWith(
            _ =>
            {
                unbounded.Dispose();
                linked.Dispose();
                expiry.Dispose();
                late?.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new EnvelopeCall(AwaitAsync(sent, bound, cancellationToken), Task.WhenAny(finished, released.Task));
    }

    public static CallResult Classify(Exception exception) => exception switch
    {
        SiloUnavailableException => new CallResult.Unconfirmed(),
        OrleansMessageRejectionException or ClientNotAvailableException or GatewayTooBusyException or ConnectionFailedException => new CallResult.Unreachable(),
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
