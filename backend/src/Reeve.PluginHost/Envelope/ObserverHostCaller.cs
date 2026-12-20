using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal sealed class ObserverHostCaller(IHostObservers observers, BindingHomes homes, TimeProvider clock, string? process = null) : IPoolCaller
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
        var home = HomeOf(options);
        if (options.Binding is not null && home is null)
        {
            return Read(new CallResult.Unreachable(), responseInfo);
        }

        var lost = options.Binding is { } owned ? homes.LostOfBinding(owned) : home is null ? CancellationToken.None : homes.LostOf(home);

        var result = await lanes.RunAsync(
            options.Lane,
            options.Deadline,
            clock,
            cancellationToken,
            remaining =>
            {
                if (lost.IsCancellationRequested)
                {
                    return (Task.FromResult<CallResult>(new CallResult.Unreachable()), Task.CompletedTask);
                }

                var call = EnvelopeSend.Start(token => SendAsync(new HostCall(options.Binding, target, payload, remaining, home, process), home, token), remaining, clock, cancellationToken, lost, LossReach.EveryCall);
                return (call.Result, call.Settled);
            }).ConfigureAwait(false);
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

    private string? HomeOf(PoolCallOptions options) => options.Route switch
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

    private async Task<CallResult> SendAsync(HostCall call, string? home, CancellationToken cancellationToken)
    {
        var observer = await observers.FindAsync(home, cancellationToken).ConfigureAwait(false);
        return observer is null ? new CallResult.Unreachable() : await observer.HostCall(call, cancellationToken).ConfigureAwait(false);
    }
}
