using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal enum ScopeState
{
    Open,
    Gone,
    Unreachable,
}

internal interface IScopeTransport
{
    bool IsRunning { get; }

    Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken);

    Task<ScopeState> ProbeAsync(CancellationToken cancellationToken);

    Task CloseAsync();
}

internal sealed class SessionScopeTransport(PoolCalls calls, PoolReplicaId replicaId, Guid bindingId) : IScopeTransport
{
    public bool IsRunning => calls.IsPublished(replicaId);

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        calls.CallAsync(replicaId, target, request, requestInfo, responseInfo, options, cancellationToken);

    public Task<ScopeState> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(IsRunning ? ScopeState.Open : ScopeState.Gone);

    public Task CloseAsync() =>
        calls.CallAsync(
            replicaId,
            ScopeTargets.Close,
            new ScopeRef(bindingId),
            PoolPluginJson.Default.ScopeRef,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Normal),
            CancellationToken.None);
}

internal sealed class GrainScopeTransport(GrainPoolCaller caller, PooledBinding binding) : IScopeTransport
{
    public bool IsRunning => caller.IsConnected;

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        caller.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);

    public async Task<ScopeState> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!caller.IsConnected)
        {
            return ScopeState.Unreachable;
        }

        try
        {
            return await caller.ScopeIsOpenAsync(binding, PooledScope.ProbeBound, cancellationToken).ConfigureAwait(false)
                ? ScopeState.Open
                : ScopeState.Gone;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return ScopeState.Unreachable;
        }
    }

    public Task CloseAsync() => caller.CloseScopeAsync(binding, PoolDeadlines.Call, CancellationToken.None);
}
