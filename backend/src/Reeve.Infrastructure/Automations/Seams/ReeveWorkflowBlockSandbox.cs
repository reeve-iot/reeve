using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
            scoped is PooledWorkflowBlockFactory pooled
                ? new PooledBlockHostServices(scope, pooled.Owner, facade)
                : new PluginWorkflowHostServices(facade));
    }

    private static WorkflowBlockSandbox CreateSandbox(IWorkflowHostServices hostServices) => new(
            hostServices,
            DenyAllBlockServiceProvider.Instance,
            _ => PluginBlockSubCanvasRefusal.Instance,
            _ => PluginBlockExpressionRefusal.Instance);
}

internal sealed partial class WorkflowBlockFacadeScope : IDisposable, IAsyncDisposable
{
    private readonly PooledBlockRuntime? pooled;
    private readonly ILogger logger;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock poolGate = new();
    private readonly Dictionary<string, Lazy<Task<PooledScope>>> poolScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IPluginHostServices> facades = [];
    private readonly Dictionary<string, IPluginHostServices> byPluginType = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim buildGate = new(1, 1);
    private bool disposed;

    public WorkflowBlockFacadeScope(PooledBlockRuntime? pooled = null, ILogger<WorkflowBlockFacadeScope>? logger = null)
    {
        this.pooled = pooled;
        this.logger = logger ?? NullLogger<WorkflowBlockFacadeScope>.Instance;
    }

    public PooledBlockRuntime Runtime =>
        pooled ?? throw new InvalidOperationException("The workflow engine runs without plugin pools.");

    public async Task<PooledScope> PoolScopeAsync(PooledBlockOwner owner, IPluginHostServices facade, CancellationToken engineToken)
    {
        var runtime = Runtime;
        for (var retries = 0; ; retries++)
        {
            Lazy<Task<PooledScope>> open;
            lock (poolGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!poolScopes.TryGetValue(owner.PluginTypeId, out open!))
                {
                    open = new Lazy<Task<PooledScope>>(() => OpenPoolScopeAsync(runtime, owner, facade), LazyThreadSafetyMode.ExecutionAndPublication);
                    poolScopes[owner.PluginTypeId] = open;
                }
            }

            PooledScope scope;
            try
            {
                scope = await open.Value.WaitAsync(engineToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (open.Value.IsCompleted && retries == 0 && !engineToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                Forget(owner.PluginTypeId, open);
                continue;
            }
            catch (Exception) when (open.Value.IsCompleted)
            {
                Forget(owner.PluginTypeId, open);
                throw;
            }

            if (scope.Ended.IsCancellationRequested && retries == 0)
            {
                Forget(owner.PluginTypeId, open);
                StartClose(scope);
                continue;
            }

            return scope;
        }
    }

    private Task<PooledScope> OpenPoolScopeAsync(PooledBlockRuntime runtime, PooledBlockOwner owner, IPluginHostServices facade) =>
        Task.Run(() => runtime.Scopes.OpenAsync(
            new PooledScopeRequest(owner.PluginTypeId, owner.AssemblyPath, PluginExtensionGrantScope.DeriveInstanceId(owner.PluginTypeId), facade),
            lifetime.Token));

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

    private bool MarkDisposed()
    {
        lock (poolGate)
        {
            if (disposed)
            {
                return false;
            }

            disposed = true;
            return true;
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
        foreach (var open in opens)
        {
            if (!open.IsValueCreated)
            {
                continue;
            }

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

    public void Own(IPluginHostServices facade)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        facades.Add(facade);
    }

    public async Task<IPluginHostServices> GetOrBuildAsync(
        string pluginTypeId, Func<CancellationToken, Task<IPluginHostServices>> build, CancellationToken cancellationToken)
    {
        await buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (byPluginType.TryGetValue(pluginTypeId, out var built))
                return built;

            var facade = await build(cancellationToken).ConfigureAwait(false);
            Own(facade);
            byPluginType[pluginTypeId] = facade;
            return facade;
        }
        finally
        {
            buildGate.Release();
        }
    }

    public void Dispose()
    {
        if (!MarkDisposed()) return;
        StartPoolCloses();
        List<Exception>? failures = null;
        foreach (var facade in facades)
        {
            try
            {
                if (facade is IDisposable disposable)
                    disposable.Dispose();
                else if (facade is IAsyncDisposable asyncDisposable)
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
            throw new AggregateException(failures);
    }

    public async ValueTask DisposeAsync()
    {
        if (!MarkDisposed()) return;
        StartPoolCloses();
        List<Exception>? failures = null;
        foreach (var facade in facades)
        {
            try
            {
                if (facade is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (facade is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
            throw new AggregateException(failures);
    }
}
