using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

public sealed partial class PoolTypeHost(IPoolCaller host, TimeProvider timeProvider, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, PoolTypeScope> scopes = [];
    private readonly Dictionary<string, List<PoolTypeContext>> contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<PoolTypeContext> live = [];
    private readonly ILogger logger = loggerFactory.CreateLogger<PoolTypeHost>();

    private bool stopping;

    internal Action<PoolPluginLoadContext>? ContextCreated { get; init; }

    internal Action<string, string>? ContextRetired { get; init; }

    internal int ScopeCount
    {
        get
        {
            lock (gate)
            {
                return scopes.Count;
            }
        }
    }

    internal int ContextCount
    {
        get
        {
            lock (gate)
            {
                return live.Count;
            }
        }
    }

    public void Register(PoolSession session)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        session.Handle(ScopeTargets.Open, PoolPluginJson.Default.OpenScopeRequest, empty, async (request, _, _) =>
        {
            await OpenAsync(request).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(ScopeTargets.Close, PoolPluginJson.Default.ScopeRef, empty, async (request, _, token) =>
        {
            await CloseAsync(request.BindingId, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(ScopeTargets.Release, PoolPluginJson.Default.TypeReleaseRequest, empty, (request, _, _) =>
        {
            Release(request.PluginTypeId);
            return Task.FromResult(new PoolEmpty());
        });
    }

    public async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        PoolTypeScope[] open;
        lock (gate)
        {
            stopping = true;
            open = [.. scopes.Values];
        }

        try
        {
            await Task.WhenAll(open.Select(scope => CloseAsync(scope.BindingId, cancellationToken)))
                .WaitAsync(PoolInstanceHost.ShutdownBudget, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogShutdownBudgetExceeded(logger, PoolInstanceHost.ShutdownBudget);
        }

        List<PoolTypeContext> remaining;
        lock (gate)
        {
            remaining = [.. live];
            live.Clear();
            contexts.Clear();
        }

        Retire(remaining);
    }

    public async ValueTask DisposeAsync() => await CloseAllAsync(CancellationToken.None).ConfigureAwait(false);

    internal PoolHostServices? HostServicesOf(Guid bindingId)
    {
        lock (gate)
        {
            return scopes.TryGetValue(bindingId, out var scope) ? scope.HostServices : null;
        }
    }

    internal void Handle<TRequest, TResponse>(
        PoolSession session,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<PoolTypeScope, TRequest, CancellationToken, Task<TResponse>> handler,
        Func<Exception, PoolCallException?>? faultOf = null) =>
        session.Handle(target, requestInfo, responseInfo, (request, context, cancellationToken) =>
        {
            var scope = Begin(context);
            return PluginCalls.RunAsync(
                async token =>
                {
                    try
                    {
                        return await handler(scope, request, token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (faultOf is not null && exception is not OperationCanceledException)
                    {
                        if (faultOf(exception) is { } mapped)
                        {
                            throw mapped;
                        }

                        throw;
                    }
                    finally
                    {
                        scope.EndCall();
                    }
                },
                cancellationToken);
        });

    private PoolTypeScope Begin(PoolRequestContext context)
    {
        if (!context.Meta.TryGetValue(PoolRequestMeta.Binding, out var text) || !Guid.TryParseExact(text, "N", out var bindingId))
        {
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The call names no binding of this pool.");
        }

        PoolTypeScope? scope;
        lock (gate)
        {
            scopes.TryGetValue(bindingId, out scope);
        }

        return scope is not null && scope.TryBeginCall()
            ? scope
            : throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding {bindingId:N} is not open in this pool.");
    }

    private async Task OpenAsync(OpenScopeRequest request)
    {
        var grant = request.Grant;
        if (string.IsNullOrEmpty(grant.PluginTypeId))
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "A scope names the plugin type it belongs to.");
        }

        var identity = new HostCallIdentity(request.SubjectId, request.BindingId, PoolOwners.Type(grant.PluginTypeId), ForInstance: false);
        var services = new PoolHostServices(identity, grant, host, timeProvider, loggerFactory);
        List<PoolTypeContext> retired = [];
        try
        {
            lock (gate)
            {
                Admit(request, services, retired);
            }
        }
        catch
        {
            await services.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            Retire(retired);
        }
    }

    private void Admit(OpenScopeRequest request, PoolHostServices services, List<PoolTypeContext> retired)
    {
        var grant = request.Grant;
        if (stopping)
        {
            throw new PoolCallException(PluginCallCodes.PluginFailed, "The pool is shutting down and opens no scopes.");
        }

        if (scopes.TryGetValue(request.BindingId, out var existing))
        {
            throw existing.Closing is null
                ? new PoolCallException(PluginCallCodes.InstanceExists, $"The binding {request.BindingId:N} is already open in this pool.")
                : new PoolCallException(PluginCallCodes.PreviousCopyRunning, $"The binding {request.BindingId:N} is still closing in this pool.");
        }

        var context = FindOrLoad(grant);
        foreach (var other in contexts[grant.PluginTypeId].Where(other => other != context).ToList())
        {
            other.Superseded = true;
            if (other.OpenScopes == 0)
            {
                Discard(other, retired);
            }
        }

        context.Superseded = false;
        context.OpenScopes++;
        scopes.Add(request.BindingId, new PoolTypeScope(request.BindingId, request.SubjectId, context, services));
    }

    private PoolTypeContext FindOrLoad(ScopeGrant grant)
    {
        var known = contexts.GetValueOrDefault(grant.PluginTypeId);
        var found = known?.Find(context => string.Equals(context.AssemblySha256, grant.AssemblySha256, StringComparison.Ordinal));
        if (found is not null)
        {
            return found;
        }

        var loadContext = PoolPluginLoadContext.Open(grant.AssemblyPath, $"Plugin.{grant.PluginTypeId}.type.{grant.AssemblySha256}");
        try
        {
            ContextCreated?.Invoke(loadContext);
            var assembly = loadContext.LoadPluginAssembly(grant.AssemblyPath);
            var context = new PoolTypeContext(grant.PluginTypeId, grant.AssemblySha256, assembly, loadContext);
            if (known is null)
            {
                contexts.Add(grant.PluginTypeId, known = []);
            }

            known.Add(context);
            live.Add(context);
            return context;
        }
        catch
        {
            loadContext.Retire();
            throw;
        }
    }

    private async Task CloseAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        TaskCompletionSource closing;
        PoolTypeScope scope;
        var owner = false;
        lock (gate)
        {
            if (!scopes.TryGetValue(bindingId, out scope!))
            {
                return;
            }

            if (scope.Closing is null)
            {
                scope.Closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                owner = true;
            }

            closing = scope.Closing;
        }

        if (owner)
        {
            _ = RunCloseAsync(scope, closing);
        }

        await closing.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCloseAsync(PoolTypeScope scope, TaskCompletionSource closing)
    {
        var drained = scope.BeginClose();
        try
        {
            try
            {
                await drained.WaitAsync(PoolDeadlines.ScopeCloseWait, timeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                LogCloseWaitExceeded(logger, scope.BindingId, PoolDeadlines.ScopeCloseWait);
            }

            await DisposeOwnedAsync(scope).ConfigureAwait(false);
            await scope.HostServices.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, scope.BindingId);
        }
        finally
        {
            lock (gate)
            {
                scopes.Remove(scope.BindingId);
            }

            if (drained.IsCompleted)
            {
                ReleaseClaim(scope);
            }
            else
            {
                _ = drained.ContinueWith(_ => ReleaseClaim(scope), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            closing.TrySetResult();
        }
    }

    private async Task DisposeOwnedAsync(PoolTypeScope scope)
    {
        foreach (var owned in scope.TakeOwned())
        {
            try
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogOwnedDisposeFailed(logger, exception, scope.BindingId);
            }
        }
    }

    private void ReleaseClaim(PoolTypeScope scope)
    {
        List<PoolTypeContext> retired = [];
        lock (gate)
        {
            var context = scope.Type;
            context.OpenScopes--;
            if (context.OpenScopes == 0 && (context.Superseded || context.Detached))
            {
                Discard(context, retired);
            }
        }

        Retire(retired);
    }

    private void Release(string pluginTypeId)
    {
        List<PoolTypeContext> retired = [];
        lock (gate)
        {
            if (contexts.Remove(pluginTypeId, out var list))
            {
                foreach (var context in list)
                {
                    if (context.OpenScopes == 0)
                    {
                        Discard(context, retired);
                    }
                    else
                    {
                        context.Detached = true;
                    }
                }
            }
        }

        Retire(retired);
    }

    private void Discard(PoolTypeContext context, List<PoolTypeContext> retired)
    {
        if (!live.Remove(context))
        {
            return;
        }

        if (contexts.TryGetValue(context.PluginTypeId, out var list) && list.Remove(context) && list.Count == 0)
        {
            contexts.Remove(context.PluginTypeId);
        }

        retired.Add(context);
    }

    private void Retire(List<PoolTypeContext> retired)
    {
        foreach (var context in retired)
        {
            try
            {
                context.Retire();
                ContextRetired?.Invoke(context.PluginTypeId, context.AssemblySha256);
            }
            catch (Exception exception)
            {
                LogRetireFailed(logger, exception, context.PluginTypeId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The scope {BindingId} still had calls running after {Wait}; its host services are closed.")]
    private static partial void LogCloseWaitExceeded(ILogger logger, Guid bindingId, TimeSpan wait);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the scope {BindingId} failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid bindingId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing an object owned by the scope {BindingId} failed.")]
    private static partial void LogOwnedDisposeFailed(ILogger logger, Exception exception, Guid bindingId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retiring the load context of the type {PluginTypeId} failed.")]
    private static partial void LogRetireFailed(ILogger logger, Exception exception, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the plugin type scopes did not end within {Budget}.")]
    private static partial void LogShutdownBudgetExceeded(ILogger logger, TimeSpan budget);
}
