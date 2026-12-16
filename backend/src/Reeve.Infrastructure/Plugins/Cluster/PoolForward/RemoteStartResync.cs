using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed partial class RemoteStartResync(
    IServiceScopeFactory scopes,
    Lazy<IPluginInstanceManager> plugins,
    IHostApplicationLifetime lifetime,
    ILogger<RemoteStartResync> logger) : IRemoteRefreshObserver
{
    public void OnRefreshed(RemoteRefresh refresh)
    {
        Guid[] instanceIds = [.. refresh.Started.Where(instanceId => plugins.Value.GetLoadedPlugin(instanceId) is null)];
        if (instanceIds.Length > 0)
        {
            _ = ResyncAsync(instanceIds);
        }
    }

    internal async Task ResyncAsync(IReadOnlyList<Guid> instanceIds)
    {
        foreach (var instanceId in instanceIds)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<IWorkloadDeviceIngestionResolver>() is { } ingestion)
                    await ingestion.TryActivatePluginInstanceAsync(instanceId).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<IWorkloadSessionResyncRequester>()
                    .RequestResyncAsync(instanceId, lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogResyncFailed(logger, exception, instanceId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sessions of plugin instance {ModuleInstanceId}, which another replica started, could not be asked to reconnect; the adapter re-asserts its devices on its next reconnect.")]
    private static partial void LogResyncFailed(ILogger logger, Exception exception, Guid moduleInstanceId);
}
