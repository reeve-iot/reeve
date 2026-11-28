using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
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

        return CreateSandbox(facade);
    }

    private static WorkflowBlockSandbox CreateSandbox(IPluginHostServices facade) => new(
            new PluginWorkflowHostServices(facade),
            DenyAllBlockServiceProvider.Instance,
            inner => new GrantScopedSubCanvasExecutor(inner),
            inner => new GrantScopedBlockExpressions(inner));
}

internal sealed class WorkflowBlockFacadeScope : IDisposable, IAsyncDisposable
{
    private readonly List<IPluginHostServices> facades = [];
    private readonly Dictionary<string, IPluginHostServices> byPluginType = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim buildGate = new(1, 1);
    private bool disposed;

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
        if (disposed) return;
        disposed = true;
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
        if (disposed) return;
        disposed = true;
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
