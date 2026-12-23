using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal sealed class ObserverHostCaller(IHostReplicas replicas, BindingHomes homes, TimeProvider clock, string process) : IPoolCaller
{
    private readonly LaneSequencer lanes = new();

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = Write(request, requestInfo);
        var home = HomeOf(options.Route);
        var result = await lanes.RunAsync(
            options.Lane,
            options.Deadline,
            clock,
            cancellationToken,
            remaining => Deliver(new HostCall(options.Binding, target, payload, remaining, home, process), options.Route, cancellationToken)).ConfigureAwait(false);
        if (options.Binding is { } binding && HomeDoesNotKnow(result))
        {
            homes.Refused(binding);
        }

        return Read(result, responseInfo);
    }

    private static bool HomeDoesNotKnow(CallResult result) => result switch
    {
        CallResult.Failed failed => failed.Fault.Code == PluginCallCodes.InstanceUnknown,
        _ => false,
    };

    private static bool MayMove(PoolRoute? route, CallResult result) => (route, result) switch
    {
        (null or PoolRoute.Instance, CallResult.Unreachable) => true,
        (PoolRoute.Instance { MayRepeat: true }, CallResult.Unconfirmed) => true,
        _ => false,
    };

    private string? HomeOf(PoolRoute? route) => route switch
    {
        PoolRoute.Binding { HomeHint: { } hint } => hint,
        PoolRoute.Binding binding => homes.HomeOf(binding.BindingId),
        PoolRoute.Replica replica => replica.ReplicaId,
        _ => null,
    };

    private static ReadOnlyMemory<byte> Write<TRequest>(TRequest request, JsonTypeInfo<TRequest> requestInfo)
    {
        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(request, requestInfo);
        }
        catch (JsonException exception)
        {
            throw PoolPayloadFaults.Unwritable(PoolCallCodes.MalformedRequest, "request", requestInfo.Type, exception);
        }

        return bytes.Length > PoolPayloadLimits.MaxEnvelopeBytes
            ? throw new PoolCallException(PoolCallCodes.RequestTooLarge, $"The request does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes.")
            : bytes;
    }

    private static TResponse Read<TResponse>(CallResult result, JsonTypeInfo<TResponse> responseInfo) => result switch
    {
        CallResult.Ok ok => Deserialize(ok.Payload, responseInfo),
        CallResult.Failed failed => throw PoolCallException.Cut(failed.Fault.Code, failed.Fault.Message, failed.Fault.Data),
        CallResult.NotRunning => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The binding of the call is not open at its home."),
        CallResult.Unreachable => throw new PoolCallException(PoolCallCodes.SessionEnded, "No backend replica that can take the call is reachable."),
        CallResult.Unconfirmed => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call was sent and was not answered in time; whether it took effect is not known."),
        _ => throw new InvalidOperationException($"The call result {result.GetType().Name} is not a known case."),
    };

    private static TResponse Deserialize<TResponse>(ReadOnlyMemory<byte> payload, JsonTypeInfo<TResponse> responseInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(payload.Span, responseInfo)
                ?? throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty.");
        }
        catch (JsonException)
        {
            throw new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload does not fit the expected type.");
        }
    }

    private (Task<CallResult> Result, Task Settled) Deliver(HostCall call, PoolRoute? route, CancellationToken cancellationToken)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (DeliverAsync(call, route, settled, cancellationToken), settled.Task);
    }

    private async Task<CallResult> DeliverAsync(HostCall call, PoolRoute? route, TaskCompletionSource settled, CancellationToken cancellationToken)
    {
        var sent = Task.CompletedTask;
        try
        {
            if (call.Binding is { } binding && homes.LostOfBinding(binding).IsCancellationRequested)
            {
                return new CallResult.Unreachable();
            }

            if (await ChooseAsync(route, call.Home, null, cancellationToken).ConfigureAwait(false) is not { } replica)
            {
                return new CallResult.Unreachable();
            }

            var first = Send(call, replica, cancellationToken);
            sent = first.Settled;
            var result = await first.Result.ConfigureAwait(false);
            if (result is CallResult.Unreachable)
            {
                replicas.Unreachable(replica);
            }

            if (!MayMove(route, result) || await ChooseAsync(route, call.Home, replica, cancellationToken).ConfigureAwait(false) is not { } next)
            {
                return result;
            }

            var second = Send(call, next, cancellationToken);
            sent = Task.WhenAll(sent, second.Settled);
            var repeated = await second.Result.ConfigureAwait(false);
            if (repeated is CallResult.Unreachable)
            {
                replicas.Unreachable(next);
            }

            return (result, repeated) is (CallResult.Unconfirmed, CallResult.Unreachable) ? result : repeated;
        }
        finally
        {
            _ = sent.ContinueWith(_ => settled.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task<LiveReplica?> ChooseAsync(PoolRoute? route, string? home, LiveReplica? except, CancellationToken cancellationToken)
    {
        if (Choose(route, home, except) is { } known)
        {
            return known;
        }

        await replicas.ReadAsync(cancellationToken).ConfigureAwait(false);
        return Choose(route, home, except);
    }

    private LiveReplica? Choose(PoolRoute? route, string? home, LiveReplica? except) => route switch
    {
        PoolRoute.Instance instance => replicas.For(instance.InstanceId, except),
        null => replicas.Live.FirstOrDefault(replica => replica != except),
        _ => home is null ? null : replicas.Find(home),
    };

    private EnvelopeCall Send(HostCall call, LiveReplica replica, CancellationToken cancellationToken)
    {
        var lost = homes.LostOf(replica.ReplicaId, replica.Incarnation);
        return lost.IsCancellationRequested
            ? new EnvelopeCall(Task.FromResult<CallResult>(new CallResult.Unreachable()), Task.CompletedTask)
            : EnvelopeSend.Start(token => SendOutsideGrainAsync(call, replica, token), call.Deadline, clock, cancellationToken, lost, LossReach.EveryCall);
    }

    private static Task<CallResult> SendOutsideGrainAsync(HostCall call, LiveReplica replica, CancellationToken cancellationToken) =>
        Task.Run(() => replica.Observer.HostCall(call, cancellationToken), CancellationToken.None);
}
