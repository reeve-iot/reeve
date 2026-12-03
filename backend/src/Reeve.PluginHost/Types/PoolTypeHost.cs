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
    private readonly ILogger logger = loggerFactory.CreateLogger<PoolTypeHost>();

    private bool stopping;

    internal Action<PoolPluginLoadContext>? ContextCreated { get; init; }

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
                return scopes.Values.Select(scope => scope.Type).Concat(contexts.Values.SelectMany(list => list)).Distinct().Count();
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

        await Task.WhenAll(open.Select(scope => CloseAsync(scope.BindingId, cancellationToken))).ConfigureAwait(false);
        List<PoolTypeContext> remaining;
        lock (gate)
        {
            remaining = [.. contexts.Values.SelectMany(list => list)];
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
        Func<PoolTypeScope, TRequest, CancellationToken, Task<TResponse>> handler) =>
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
                contexts[grant.PluginTypeId].Remove(other);
                retired.Add(other);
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
            var context = new PoolTypeContext(grant.PluginTypeId, grant.AssemblySha256, grant.AssemblyPath, loadContext);
            context.Load();
            if (known is null)
            {
                contexts.Add(grant.PluginTypeId, known = []);
            }

            known.Add(context);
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
        try
        {
            try
            {
                await scope.BeginClose().WaitAsync(PoolDeadlines.ScopeCloseWait, timeProvider).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                LogCloseWaitExceeded(logger, scope.BindingId, PoolDeadlines.ScopeCloseWait);
            }

            await scope.HostServices.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, scope.BindingId);
        }
        finally
        {
            try
            {
                Retire(Leave(scope));
            }
            finally
            {
                closing.TrySetResult();
            }
        }
    }

    private List<PoolTypeContext> Leave(PoolTypeScope scope)
    {
        List<PoolTypeContext> retired = [];
        lock (gate)
        {
            scopes.Remove(scope.BindingId);
            var context = scope.Type;
            context.OpenScopes--;
            if (context.OpenScopes == 0 && (context.Superseded || context.Detached))
            {
                Forget(context);
                retired.Add(context);
            }
        }

        return retired;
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
                        retired.Add(context);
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

    private void Forget(PoolTypeContext context)
    {
        if (contexts.TryGetValue(context.PluginTypeId, out var list) && list.Remove(context) && list.Count == 0)
        {
            contexts.Remove(context.PluginTypeId);
        }
    }

    private static void Retire(List<PoolTypeContext> retired)
    {
        foreach (var context in retired)
        {
            context.Retire();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The scope {BindingId} still had calls running after {Wait}; its host services are closed.")]
    private static partial void LogCloseWaitExceeded(ILogger logger, Guid bindingId, TimeSpan wait);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the scope {BindingId} failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid bindingId);
}
