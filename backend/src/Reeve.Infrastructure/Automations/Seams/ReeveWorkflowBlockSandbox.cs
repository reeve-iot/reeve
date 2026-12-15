using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowBlockSandbox(ILoggerFactory loggerFactory) : IWorkflowBlockSandbox
{
    public async Task<WorkflowBlockSandbox?> SandboxAsync(
        IWorkflowBlockFactory factory, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (factory is not IPluginScopedBlockFactory scoped)
            return null;

        if (scoped is not PooledWorkflowBlockFactory pooled)
            throw new InvalidOperationException("The workflow block does not belong to a plugin type that runs in a pool.");

        var facade = await services.GetRequiredService<WorkflowBlockFacadeScope>().GetOrBuildAsync(
            scoped.OwnerPluginTypeId,
            ct => PluginExtensionGrantScope.BuildAsync(
                services,
                scoped.OwnerPluginTypeId,
                scoped.RequestedFallback,
                loggerFactory.CreateLogger($"WorkflowBlock.{scoped.OwnerPluginTypeId}"),
                builtOn: null,
                ct),
            cancellationToken).ConfigureAwait(false);

        var scope = services.GetRequiredService<WorkflowBlockFacadeScope>();
        return CreateSandbox(
            new PooledBlockHostServices(scope, pooled.Owner, facade));
    }

    private static WorkflowBlockSandbox CreateSandbox(IWorkflowHostServices hostServices) => new(
            hostServices,
            DenyAllBlockServiceProvider.Instance,
            _ => PluginBlockSubCanvasRefusal.Instance,
            _ => PluginBlockExpressionRefusal.Instance);
}

internal sealed partial class WorkflowBlockFacadeScope : IDisposable, IAsyncDisposable
{
    private readonly PooledBlockRuntime pooled;
    private readonly ILogger logger;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock poolGate = new();
    private readonly Dictionary<string, Lazy<Task<PooledScope>>> poolScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IPluginHostServices> facades = [];
    private readonly Dictionary<string, IPluginHostServices> byPluginType = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim buildGate = new(1, 1);
    private bool disposed;

    public WorkflowBlockFacadeScope(PooledBlockRuntime pooled, ILogger<WorkflowBlockFacadeScope> logger)
    {
        this.pooled = pooled;
        this.logger = logger;
    }

    public PooledBlockRuntime Runtime => pooled;

    public Task<PooledScope> PoolScopeAsync(PooledPartsOwner owner, IPluginHostServices facade, CancellationToken engineToken) =>
        PoolScopeAsync(owner, facade, run: null, engineToken);

    public async Task<PooledScope> PoolScopeAsync(PooledPartsOwner owner, IPluginHostServices facade, PooledRunContext? run, CancellationToken engineToken)
    {
        var runtime = Runtime;
        for (var retries = 0; ; retries++)
        {
            Lazy<Task<PooledScope>> open;
            Task<PooledScope> opening;
            lock (poolGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!poolScopes.TryGetValue(owner.PluginTypeId, out open!))
                {
                    open = new Lazy<Task<PooledScope>>(() => OpenPoolScopeAsync(runtime, owner, facade, run), LazyThreadSafetyMode.ExecutionAndPublication);
                    poolScopes[owner.PluginTypeId] = open;
                }

                opening = open.Value;
            }

            PooledScope scope;
            try
            {
                scope = await opening.WaitAsync(engineToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (opening.IsCompleted && retries == 0 && !engineToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                Forget(owner.PluginTypeId, open);
                continue;
            }
            catch (Exception) when (OpenFailed(opening))
            {
                Forget(owner.PluginTypeId, open);
                throw;
            }

            if (!scope.IsRunning && retries == 0)
            {
                Forget(owner.PluginTypeId, open);
                StartClose(scope);
                continue;
            }

            return scope;
        }
    }

    internal static bool OpenFailed(Task open) => open.IsFaulted || open.IsCanceled;

    private Task<PooledScope> OpenPoolScopeAsync(PooledBlockRuntime runtime, PooledPartsOwner owner, IPluginHostServices facade, PooledRunContext? run)
    {
        var token = lifetime.Token;
        var request = owner.ScopeRequest(PluginExtensionGrantScope.DeriveInstanceId(owner.PluginTypeId), facade) with { Run = run };
        return Task.Run(() => runtime.Scopes.OpenAsync(request, token), token);
    }

    private void Forget(string pluginTypeId, Lazy<Task<PooledScope>> open)
    {
        lock (poolGate)
        {
            if (poolScopes.TryGetValue(pluginTypeId, out var held) && ReferenceEquals(held, open))
            {
                poolScopes.Remove(pluginTypeId);
            }
        }
    }

    private List<(IPluginHostServices Facade, string Label)>? MarkDisposed()
    {
        lock (poolGate)
        {
            if (disposed)
            {
                return null;
            }

            disposed = true;
            return [.. facades.Select(facade => (facade, FacadeLabel(facade)))];
        }
    }

    private void StartPoolCloses()
    {
        List<Lazy<Task<PooledScope>>> opens;
        lock (poolGate)
        {
            opens = [.. poolScopes.Values];
            poolScopes.Clear();
        }

        lifetime.Cancel();
        lifetime.Dispose();
        foreach (var open in opens)
        {
            var task = open.Value;
            if (task.IsCompletedSuccessfully)
            {
                StartClose(task.Result);
            }
            else if (!task.IsCompleted)
            {
                _ = task.ContinueWith(
                    opened => StartClose(opened.Result),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion,
                    TaskScheduler.Default);
            }
        }
    }

    private void StartClose(PooledScope scope) => _ = CloseAsync(scope);

    private async Task CloseAsync(PooledScope scope)
    {
        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, scope.PluginTypeId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool scope of the plugin type {PluginTypeId} did not close with its workflow run.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, string pluginTypeId);

    public void Own(IPluginHostServices facade) => Register(facade, null);

    private void Register(IPluginHostServices facade, string? pluginTypeId)
    {
        lock (poolGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            facades.Add(facade);
            if (pluginTypeId is not null)
            {
                byPluginType[pluginTypeId] = facade;
            }
        }
    }

    public async Task<IPluginHostServices> GetOrBuildAsync(
        string pluginTypeId, Func<CancellationToken, Task<IPluginHostServices>> build, CancellationToken cancellationToken)
    {
        await buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (poolGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (byPluginType.TryGetValue(pluginTypeId, out var built))
                    return built;
            }

            var facade = await build(cancellationToken).ConfigureAwait(false);
            Register(facade, pluginTypeId);
            return facade;
        }
        finally
        {
            buildGate.Release();
        }
    }

    public void Dispose()
    {
        var owned = MarkDisposed();
        if (owned is null) return;
        StartPoolCloses();
        foreach (var (facade, label) in owned)
        {
            if (facade is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception exception)
                {
                    LogFacadeDisposeFailed(logger, exception, label);
                }
            }
            else if (facade is IAsyncDisposable asyncDisposable)
            {
                _ = DisposeFacadeAsync(asyncDisposable, label);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        var owned = MarkDisposed();
        if (owned is null) return;
        StartPoolCloses();
        foreach (var (facade, label) in owned)
        {
            if (facade is IAsyncDisposable asyncDisposable)
            {
                await DisposeFacadeAsync(asyncDisposable, label).ConfigureAwait(false);
            }
            else if (facade is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception exception)
                {
                    LogFacadeDisposeFailed(logger, exception, label);
                }
            }
        }
    }

    private async Task DisposeFacadeAsync(IAsyncDisposable asyncDisposable, string label)
    {
        try
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFacadeDisposeFailed(logger, exception, label);
        }
    }

    private string FacadeLabel(IPluginHostServices facade)
    {
        foreach (var (pluginTypeId, built) in byPluginType)
        {
            if (ReferenceEquals(built, facade))
            {
                return pluginTypeId;
            }
        }

        return facade.GetType().Name;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin host facade {Facade} did not dispose with its workflow run.")]
    private static partial void LogFacadeDisposeFailed(ILogger logger, Exception exception, string facade);
}
