using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginPackaging.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

public sealed partial class PoolTypeHost : IAsyncDisposable, IPoolTypeClaims, Envelope.IScopeHost
{
    private readonly IPoolCaller host;
    private readonly PoolPluginFiles files;
    private readonly PoolInstanceHost instances;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly object gate = new();
    private readonly Dictionary<Guid, PoolTypeScope> scopes = [];
    private readonly Dictionary<string, List<PoolTypeContext>> contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<PoolTypeContext> live = [];
    private readonly ILogger logger;

    private bool stopping;
    private TeardownClock? shutdownClock;

    internal PoolTypeHost(IPoolCaller host, PoolPluginFiles files, PoolInstanceHost instances, TimeProvider timeProvider, ILoggerFactory loggerFactory)
    {
        this.host = host;
        this.files = files;
        this.instances = instances;
        this.timeProvider = timeProvider;
        this.loggerFactory = loggerFactory;
        logger = loggerFactory.CreateLogger<PoolTypeHost>();
    }

    internal Action<PluginLoadContext>? ContextCreated { get; init; }

    internal Action<string, string>? ContextRetired { get; init; }

    internal Envelope.IInstanceCalls? InstanceCalls { get; init; }

    internal Envelope.IPoolObservations? Observations { get; init; }

    internal Envelope.BindingHomes? Homes { get; init; }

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

    public void Register(IPoolHandlers handlers)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        handlers.Handle(ScopeTargets.Open, PoolPluginJson.Default.OpenScopeRequest, empty, async (request, _, cancellationToken) =>
        {
            await OpenAsync(request, cancellationToken).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(ScopeTargets.Close, PoolPluginJson.Default.ScopeRef, empty, async (request, _, token) =>
        {
            await CloseAsync(request.BindingId, new TeardownClock(PoolDeadlines.Teardown, timeProvider), token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        handlers.Handle(ScopeTargets.Release, PoolPluginJson.Default.TypeReleaseRequest, empty, (request, _, _) =>
        {
            Release(request.PluginTypeId);
            return Task.FromResult(new PoolEmpty());
        });
    }

    internal async Task CloseAllAsync(TeardownClock clock)
    {
        var spent = clock.Ended;
        PoolTypeScope[] open;
        lock (gate)
        {
            stopping = true;
            shutdownClock = clock;
            open = [.. scopes.Values];
        }

        var closing = Task.WhenAll(open.Select(scope => BeginClose(scope.BindingId, clock)?.Closing).OfType<Task>());
        if (!await clock.WaitAsync(closing).ConfigureAwait(false) && !spent)
        {
            LogShutdownBudgetExceeded(logger, clock.Budget);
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

    public async ValueTask DisposeAsync()
    {
        TeardownClock? clock;
        lock (gate)
        {
            clock = shutdownClock;
        }

        await CloseAllAsync(clock ?? new TeardownClock(PoolInstanceHost.ShutdownBudget, timeProvider)).ConfigureAwait(false);
    }

    internal StepScope StepScopeOf(PoolTypeScope scope)
    {
        var home = Homes?.HomeKeyOf(scope.BindingId);
        return new StepScope(scope.BindingId, home?.ReplicaId, home?.Incarnation, scope.Grant);
    }

    internal PoolHostServices? HostServicesOf(Guid bindingId)
    {
        lock (gate)
        {
            return scopes.TryGetValue(bindingId, out var scope) ? scope.HostServices : null;
        }
    }

    internal void Handle<TRequest, TResponse>(
        IPoolHandlers handlers,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<PoolTypeScope, TRequest, CancellationToken, Task<TResponse>> handler,
        Func<Exception, PoolCallException?>? faultOf = null) =>
        handlers.Handle(target, requestInfo, responseInfo, (request, context, cancellationToken) =>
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

        return scope is not null && Serves(scope, context) && scope.TryBeginCall()
            ? scope
            : throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The binding {bindingId:N} is not open in this pool.");
    }

    private static bool Serves(PoolTypeScope scope, PoolRequestContext context) =>
        (!context.Meta.TryGetValue(PoolRequestMeta.Subject, out var subject) || subject == scope.SubjectId.ToString("N"))
        && (!context.Meta.TryGetValue(PoolRequestMeta.Type, out var type) || string.Equals(type, scope.Type.PluginTypeId, StringComparison.OrdinalIgnoreCase));

    async Task<ReadOnlyMemory<byte>> Envelope.IScopeHost.OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken)
    {
        var request = System.Text.Json.JsonSerializer.Deserialize(opening.Span, PoolPluginJson.Default.OpenScopeRequest)
            ?? throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "The scope open request is empty.");
        await OpenAsync(request, cancellationToken).ConfigureAwait(false);
        if (!describe)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        try
        {
            var described = await instances.DescribeAsync(
                new DescribeTypeRequest(request.Grant.AssemblyPath, request.Grant.PluginTypeId, request.Grant.FilesDigest), cancellationToken).ConfigureAwait(false);
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(described, PoolPluginJson.Default.PluginTypeDescriptor);
        }
        catch
        {
            await CloseAsync(request.BindingId, new TeardownClock(PoolDeadlines.Teardown, timeProvider), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    Task Envelope.IScopeHost.ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        Release(pluginTypeId);
        return Task.CompletedTask;
    }

    Task Envelope.IScopeHost.CloseAsync(Guid bindingId, CancellationToken cancellationToken) =>
        CloseAsync(bindingId, new TeardownClock(PoolDeadlines.Teardown, timeProvider), cancellationToken);

    private IOutputPluginLocator OutputPluginsOf(string pluginTypeId)
    {
        var local = new PoolOutputPluginLocator(instances, pluginTypeId);
        return Observations is { } observations && InstanceCalls is { } calls
            ? new PoolWideOutputPluginLocator(local, pluginTypeId, observations, calls)
            : local;
    }

    private async Task OpenAsync(OpenScopeRequest request, CancellationToken cancellationToken)
    {
        var grant = request.Grant;
        if (string.IsNullOrEmpty(grant.PluginTypeId))
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "A scope names the plugin type it belongs to.");
        }

        var build = await files.EnsureAsync(grant.PluginTypeId, grant.FilesDigest, cancellationToken).ConfigureAwait(false);
        var identity = new HostCallIdentity(request.SubjectId, request.BindingId, PoolOwners.Type(grant.PluginTypeId), ForInstance: false);
        var services = new PoolHostServices(identity, grant, host, timeProvider, loggerFactory, outputPlugins: OutputPluginsOf(grant.PluginTypeId));
        List<PoolTypeContext> retired = [];
        try
        {
            lock (gate)
            {
                Admit(request, build, services, retired, cancellationToken);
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

    private void Admit(OpenScopeRequest request, FetchedBuild build, PoolHostServices services, List<PoolTypeContext> retired, CancellationToken cancellationToken)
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

        var context = FindOrLoad(grant, build, out var created);
        if (created && cancellationToken.IsCancellationRequested)
        {
            Discard(context, retired);
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var other in contexts[grant.PluginTypeId].Where(other => other != context).ToList())
        {
            other.Superseded = true;
            if (other.Claims == 0)
            {
                Discard(other, retired);
            }
        }

        context.Superseded = false;
        context.Claims++;
        scopes.Add(request.BindingId, new PoolTypeScope(request.BindingId, request.SubjectId, context, services, grant, logger));
    }

    private PoolTypeContext FindOrLoad(ScopeGrant grant, FetchedBuild build, out bool created)
    {
        created = false;
        var known = contexts.GetValueOrDefault(grant.PluginTypeId);
        var found = known?.Find(context => context.ServesBuildOf(grant));
        if (found is not null)
        {
            return found;
        }

        PluginLoadContext? loadContext = null;
        try
        {
            build.Check();
            var assemblyPath = build.PathOf(grant.AssemblyPath);
            loadContext = PoolFactoryScan.Open(assemblyPath, ContextName(grant));
            ContextCreated?.Invoke(loadContext);
            var assembly = PoolFactoryScan.LoadAssembly(loadContext, assemblyPath);
            PoolFactoryScan.ReportPartialLoad(assembly, logger);
            var context = new PoolTypeContext(grant.PluginTypeId, grant.AssemblySha256, grant.FilesDigest, assembly, loadContext, this);
            if (known is null)
            {
                known = [];
                contexts.Add(grant.PluginTypeId, known);
            }

            known.Add(context);
            live.Add(context);
            created = true;
            return context;
        }
        catch (PoolCallException exception) when (PoolFactoryScan.LogIfNotLoadable(exception, logger))
        {
            throw;
        }
        catch
        {
            loadContext?.Retire();
            throw;
        }
    }

    private static string ContextName(ScopeGrant grant) =>
        $"Plugin.{grant.PluginTypeId}.type.{grant.AssemblySha256}.{grant.FilesDigest}";

    private async Task CloseAsync(Guid bindingId, TeardownClock clock, CancellationToken cancellationToken)
    {
        if (BeginClose(bindingId, clock) is not { } begun)
        {
            return;
        }

        var waiting = begun.Closing.WaitAsync(cancellationToken);
        if (!await clock.WaitAsync(waiting).ConfigureAwait(false))
        {
            var overran = begun.Clock.Overran($"the binding {bindingId:N}");
            LogTeardownOverran(logger, overran.Message);
            throw overran;
        }

        await waiting.ConfigureAwait(false);
    }

    private (Task Closing, TeardownClock Clock)? BeginClose(Guid bindingId, TeardownClock clock)
    {
        TaskCompletionSource closing;
        PoolTypeScope scope;
        var owner = false;
        lock (gate)
        {
            if (!scopes.TryGetValue(bindingId, out scope!))
            {
                return null;
            }

            if (scope.Closing is null)
            {
                scope.Closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                scope.ClosingClock = clock.Fork();
                owner = true;
            }

            closing = scope.Closing;
        }

        if (owner)
        {
            _ = RunCloseAsync(scope, closing, scope.ClosingClock!);
        }

        return (closing.Task, scope.ClosingClock!);
    }

    private async Task RunCloseAsync(PoolTypeScope scope, TaskCompletionSource closing, TeardownClock clock)
    {
        var drained = scope.BeginClose();
        try
        {
            clock.Enter("the calls running in the scope");
            await clock.WaitAsync(WaitForCallsAsync(scope, drained)).ConfigureAwait(false);
            await scope.DisposeOwnedAsync(clock).ConfigureAwait(false);
            clock.Enter("the host services of the scope");
            await scope.HostServices.DisposeAsync(clock).ConfigureAwait(false);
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
                ReleaseClaim(scope.Type);
            }
            else
            {
                _ = drained.ContinueWith(_ => ReleaseClaim(scope.Type), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            closing.TrySetResult();
        }
    }

    private async Task WaitForCallsAsync(PoolTypeScope scope, Task drained)
    {
        try
        {
            await drained.WaitAsync(PoolDeadlines.ScopeCloseWait, timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogCloseWaitExceeded(logger, scope.BindingId, PoolDeadlines.ScopeCloseWait);
        }
    }

    bool IPoolTypeClaims.TryClaim(PoolTypeContext context)
    {
        lock (gate)
        {
            if (!live.Contains(context))
            {
                return false;
            }

            context.Claims++;
            return true;
        }
    }

    void IPoolTypeClaims.Release(PoolTypeContext context) => ReleaseClaim(context);

    private void ReleaseClaim(PoolTypeContext context)
    {
        List<PoolTypeContext> retired = [];
        lock (gate)
        {
            context.Claims--;
            if (context.Claims == 0 && (context.Superseded || context.Detached))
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
                    if (context.Claims == 0)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Text}")]
    private static partial void LogTeardownOverran(ILogger logger, string text);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The scope {BindingId} still had calls running after {Wait}; its host services are closed.")]
    private static partial void LogCloseWaitExceeded(ILogger logger, Guid bindingId, TimeSpan wait);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the scope {BindingId} failed.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid bindingId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retiring the load context of the type {PluginTypeId} failed.")]
    private static partial void LogRetireFailed(ILogger logger, Exception exception, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the plugin type scopes did not end within {Budget}.")]
    private static partial void LogShutdownBudgetExceeded(ILogger logger, TimeSpan budget);
}
