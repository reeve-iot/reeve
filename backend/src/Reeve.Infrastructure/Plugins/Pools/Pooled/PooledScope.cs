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
    private readonly ILogger logger;
    private int disposed;

    internal PooledScope(PooledBinding binding, string assemblySha256, PoolCalls calls, PooledBindings bindings, ILogger logger)
    {
        this.binding = binding;
        AssemblySha256 = assemblySha256;
        this.calls = calls;
        this.bindings = bindings;
        this.logger = logger;
    }

    public Guid BindingId => binding.BindingId;

    public string PluginTypeId => binding.PluginTypeId;

    public PoolReplicaId ReplicaId => binding.ReplicaId;

    public CancellationToken Ended => binding.Ended;

    public string AssemblySha256 { get; }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken,
        string? owner = null)
    {
        if (Ended.IsCancellationRequested || !calls.IsPublished(ReplicaId))
        {
            throw PooledCallFailures.PoolNotRunning();
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Ended);
        try
        {
            return await calls.CallAsync(
                ReplicaId,
                target,
                request,
                requestInfo,
                responseInfo,
                new PoolCallOptions(deadline, Owner: owner ?? PoolOwners.Type(PluginTypeId), Class: PoolCallClass.Normal, Binding: BindingId),
                bound.Token).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Ended.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunning();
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
                new PoolCallOptions(PoolDeadlines.Call, Owner: PoolOwners.Type(pluginTypeId), Class: PoolCallClass.Normal),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            LogCloseUnknown(logger, bindingId, pluginTypeId);
        }
        catch (PoolCallException exception)
        {
            LogCloseFailed(logger, bindingId, pluginTypeId, exception.Code, PoolCallLimits.CutMessage(exception.Message));
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The pool holds no scope {BindingId:N} of the plugin type {PluginTypeId} to close.")]
    private static partial void LogCloseUnknown(ILogger logger, Guid bindingId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool did not close the scope {BindingId:N} of the plugin type {PluginTypeId}: {Code}: {Message}")]
    private static partial void LogCloseFailed(ILogger logger, Guid bindingId, string pluginTypeId, string code, string? message);
}
