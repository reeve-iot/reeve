using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginWorkloadIngestionHooks(IServiceScopeFactory serviceScopeFactory, ILogger logger)
{
    internal async ValueTask RetireAsync(Guid instanceId, bool blockFutureResolutions = true)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.RetirePluginInstanceAsync(instanceId, blockFutureResolutions).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Retiring workload ingestion for plugin instance {InstanceId} failed.", instanceId);
        }
    }

    internal async ValueTask ForgetAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.ForgetPluginInstanceAsync(instanceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Forgetting workload ingestion for removed plugin instance {InstanceId} failed.", instanceId);
        }
    }

    internal async ValueTask<bool> TryActivateAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<IWorkloadDeviceIngestionResolver>();
            return ingestion is not null && await ingestion.TryActivatePluginInstanceAsync(instanceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Activating workload ingestion for plugin instance {InstanceId} failed.", instanceId);
            return false;
        }
    }

    internal async ValueTask ActivateAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.ActivatePluginInstanceAsync(instanceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Activating workload ingestion for plugin instance {InstanceId} failed.", instanceId);
        }
    }
}
