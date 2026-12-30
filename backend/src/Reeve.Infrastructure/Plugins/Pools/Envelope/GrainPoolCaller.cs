using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class GrainPoolCaller : IPoolCaller, IDisposable
{
    private readonly string poolId;
    private readonly IPoolClients clients;
    private readonly PooledBindings bindings;
    private readonly string process;
    private readonly TimeProvider clock;
    private readonly Func<IGrainFactory, IPoolGrains> grainsOf;
    private readonly Func<IGrainFactory, IPoolScopeGrains> scopesOf;
    private readonly GatedPoolCaller gate;

    public GrainPoolCaller(string poolId, IPoolClients clients, PooledBindings bindings, string process, TimeProvider clock, Func<IGrainFactory, IPoolGrains>? grainsOf = null, Func<IGrainFactory, IPoolScopeGrains>? scopesOf = null)
    {
        this.poolId = poolId;
        this.clients = clients;
        this.bindings = bindings;
        this.process = process;
        this.clock = clock;
        this.grainsOf = grainsOf ?? (client => new ClusterClientGrains(client));
        this.scopesOf = scopesOf ?? (client => new ClusterClientScopeGrains(client));
        gate = new GatedPoolCaller(new Sender(this), clock);
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        gate.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);

    public void Dispose() => gate.Dispose();

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = Resolve(options);
        var connected = ConnectedOf(clients.For(poolId));
        var call = new PoolCall(target, Write(request, requestInfo), resolved.Binding?.BindingId, options.Deadline, process, (options.Route as PoolRoute.Instance)?.Incarnation);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, resolved.Ended);
        try
        {
            var result = await EnvelopeSend.RunAsync(token => grainsOf(connected.Client).CallAsync(resolved.Route, call, token), options.Deadline, clock, bound.Token, connected.Lost).ConfigureAwait(false);
            return Read(result, responseInfo, sessionLost: resolved.Route is PoolCallRoute.Scope && connected.Lost.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && resolved.Binding is { } binding && binding.Ended.IsCancellationRequested)
        {
            throw BindingEnded(binding);
        }
    }

    public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => grainsOf(ConnectedOf(clients.For(poolId)).Client).FeedAsync(instanceId, delivery);

    public async Task<PluginTypeDescriptor> DescribeAsync(TypeDescribe request, TimeSpan deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connected = ConnectedOf(clients.For(poolId));
        var result = await EnvelopeSend.RunAsync(_ => grainsOf(connected.Client).DescribeAsync(poolId, request), deadline, clock, cancellationToken, connected.Lost).ConfigureAwait(false);
        return Deserialize(Settle(result, connected.Lost.IsCancellationRequested), PoolPluginJson.Default.PluginTypeDescriptor);
    }

    public PoolBuildSpread Builds => clients.For(poolId) is PoolClientResult.Connected connected ? connected.Builds : new PoolBuildSpread.Uniform();

    public bool IsConnected => clients.For(poolId) is PoolClientResult.Connected { Lost.IsCancellationRequested: false };

    public async Task<ReadOnlyMemory<byte>> OpenScopeAsync(PooledBinding binding, ScopeOpen open, TimeSpan deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connected = ConnectedOf(clients.For(poolId));
        var key = ScopeKeys.Of(binding.PluginTypeId, binding.BindingId);
        var result = await EnvelopeSend.RunAsync(_ => scopesOf(connected.Client).OpenAsync(key, open), deadline, clock, cancellationToken, connected.Lost).ConfigureAwait(false);
        return Settle(result, connected.Lost.IsCancellationRequested);
    }

    public async Task CloseScopeAsync(PooledBinding binding, TimeSpan deadline, CancellationToken cancellationToken)
    {
        var connected = ConnectedOf(clients.For(poolId));
        var key = ScopeKeys.Of(binding.PluginTypeId, binding.BindingId);
        using var expiry = new CancellationTokenSource(deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            await scopesOf(connected.Client).CloseAsync(key, binding.BindingId).WaitAsync(bound.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PoolCallException(PoolCallCodes.SessionEnded, $"The scope of the pool {poolId} could not be closed: {exception.GetType().Name}.");
        }
    }

    public async Task<bool> ScopeIsOpenAsync(PooledBinding binding, TimeSpan deadline, CancellationToken cancellationToken)
    {
        var connected = ConnectedOf(clients.For(poolId));
        var key = ScopeKeys.Of(binding.PluginTypeId, binding.BindingId);
        using var expiry = new CancellationTokenSource(deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token, connected.Lost);
        return await scopesOf(connected.Client).IsOpenAsync(key, binding.BindingId).WaitAsync(bound.Token).ConfigureAwait(false);
    }

    private static PoolCallException BindingEnded(PooledBinding binding) =>
        new(PoolCallCodes.SessionEnded, $"The binding {binding.BindingId:N} has ended.");

    private readonly record struct Resolved(PoolCallRoute Route, PooledBinding? Binding, CancellationToken Ended);

    private Resolved Resolve(PoolCallOptions options) => options.Route switch
    {
        PoolRoute.Instance instance => new Resolved(new PoolCallRoute.Instance(instance.InstanceId), null, CancellationToken.None),
        PoolRoute.Binding binding => ResolveBinding(binding.BindingId),
        null => throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The call names no instance and no binding."),
        _ => throw new InvalidOperationException($"The pool route {options.Route.GetType().Name} is not a known case."),
    };

    private Resolved ResolveBinding(Guid id)
    {
        var binding = bindings.Find(id) ?? throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding {id:N} is not open.");
        return binding.Ended.IsCancellationRequested ? throw BindingEnded(binding) : new Resolved(PoolCallRoute.Of(binding), binding, binding.Ended);
    }

    private PoolClientResult.Connected ConnectedOf(PoolClientResult result) => result switch
    {
        PoolClientResult.Connected connected => connected,
        PoolClientResult.NotConnected notConnected => throw new PoolCallException(PoolCallCodes.SessionEnded, $"The pool {poolId} is not connected: {notConnected.Reason}"),
        PoolClientResult.Unknown => throw new PoolCallException(PoolCallCodes.SessionEnded, $"This replica holds no client for the pool {poolId}."),
        _ => throw new InvalidOperationException($"The pool client result {result.GetType().Name} is not a known case."),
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

    private TResponse Read<TResponse>(CallResult result, JsonTypeInfo<TResponse> responseInfo, bool sessionLost) =>
        Deserialize(Settle(result, sessionLost), responseInfo);

    private ReadOnlyMemory<byte> Settle(CallResult result, bool sessionLost) => result switch
    {
        CallResult.Ok ok => ok.Payload,
        CallResult.Failed failed => throw PoolCallException.Cut(failed.Fault.Code, failed.Fault.Message, failed.Fault.Data),
        CallResult.NotRunning => throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance or scope the call names is not running in the pool {poolId}."),
        CallResult.Unreachable => throw new PoolCallException(PoolCallCodes.SessionEnded, $"The pool {poolId} could not be reached; the call was not sent."),
        CallResult.Unconfirmed when sessionLost => throw new PoolCallException(PoolCallCodes.SessionEnded, $"The connection to the pool {poolId} was lost while the call was in flight; whether it took effect is not known."),
        CallResult.Unconfirmed => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, $"The call was sent to the pool {poolId} and was not answered in time; whether it took effect is not known."),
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

    private sealed class Sender(GrainPoolCaller owner) : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken) =>
            owner.SendAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
    }
}
