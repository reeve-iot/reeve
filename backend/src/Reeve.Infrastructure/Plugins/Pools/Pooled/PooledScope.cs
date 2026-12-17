using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PooledScope : IAsyncDisposable
{
    private readonly PooledBinding binding;
    private readonly PoolCalls calls;
    private readonly PooledBindings bindings;
    private readonly PooledWorkPlaces places;
    private readonly ILogger logger;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    internal PooledScope(PooledBinding binding, string poolId, string assemblySha256, PoolCalls calls, PooledBindings bindings, PooledWorkPlaces places, ILogger logger)
    {
        this.places = places;
        this.binding = binding;
        PoolId = poolId;
        AssemblySha256 = assemblySha256;
        this.calls = calls;
        this.bindings = bindings;
        this.logger = logger;
    }

    public Guid BindingId => binding.BindingId;

    public string PluginTypeId => binding.PluginTypeId;

    public PoolReplicaId ReplicaId => binding.ReplicaId;

    internal string PoolId { get; }

    public CancellationToken Ended => binding.Ended;

    public string AssemblySha256 { get; }

    internal Task Closed => closed.Task;

    public bool IsRunning => !Ended.IsCancellationRequested && calls.IsPublished(ReplicaId);

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken,
        string? work = null,
        bool refuseWhenWorkPlacesTaken = false)
    {
        if (!IsRunning)
        {
            throw calls.Failures.PoolNotRunning(PoolId);
        }

        var owner = work is null ? PoolOwners.Type(PluginTypeId) : PoolOwners.TypeWork(PluginTypeId, work);
        using var place = work is null
            ? null
            : places.TryTake(ReplicaId, owner, work, refuseWhenWorkPlacesTaken) ?? throw new PooledWorkPlacesTakenException(owner);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Ended);
        try
        {
            return await calls.CallAsync(
                ReplicaId,
                target,
                request,
                requestInfo,
                responseInfo,
                new PoolCallOptions(deadline, Owner: owner, Class: PoolCallClass.Normal, Route: new PoolRoute.Binding(BindingId), Work: work),
                bound.Token).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw calls.Failures.Map(exception, PoolId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Ended.IsCancellationRequested)
        {
            throw calls.Failures.PoolNotRunning(PoolId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (calls.IsPublished(ReplicaId))
            {
                await CloseRemoteAsync(calls, logger, ReplicaId, BindingId, PluginTypeId).ConfigureAwait(false);
            }
        }
        finally
        {
            bindings.Unbind(binding);
            closed.TrySetResult();
        }
    }

    internal static async Task CloseRemoteAsync(PoolCalls calls, ILogger logger, PoolReplicaId replicaId, Guid bindingId, string pluginTypeId)
    {
        if (!calls.IsPublished(replicaId))
        {
            return;
        }

        try
        {
            await calls.CallAsync(
                replicaId,
                ScopeTargets.Close,
                new ScopeRef(bindingId),
                PoolPluginJson.Default.ScopeRef,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Normal),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            LogCloseFailed(logger, bindingId, pluginTypeId, exception.Code, PoolCallLimits.CutMessage(exception.Message));
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, bindingId, pluginTypeId, exception.GetType().Name, PoolCallLimits.CutMessage(exception.Message));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool did not close the scope {BindingId:N} of the plugin type {PluginTypeId}: {Code}: {Message}")]
    private static partial void LogCloseFailed(ILogger logger, Guid bindingId, string pluginTypeId, string code, string? message);
}
