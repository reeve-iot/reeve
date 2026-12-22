using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginHostedService(
    IPluginInstanceManager pluginInstanceManager,
    PluginRegistry pluginRegistry,
    PluginArtifactBootReconciler artifactBootReconciler,
    PluginOrphanArtifactBootReporter orphanArtifactReporter,
    IServiceScopeFactory serviceScopeFactory,
    IPluginInstanceRowStore instanceRows,
    PluginStartupState startupState,
    IReplicaPhase replicaPhase,
    ILogger<PluginHostedService> logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _bootCheck = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var reported = await orphanArtifactReporter.ReportAsync(cancellationToken);
            if (reported > 0)
                logger.LogWarning("Plugin orphan report: {Count} on-disk plugin artifact(s) have no installation record. None were removed.", reported);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plugin orphan-artifact report failed; continuing boot with whatever artifacts are on disk.");
        }

        foreach (var factory in pluginRegistry.GetAll())
        {
            await PluginSensitiveConfigMigrationPass.RunFactoryBestEffortAsync(
                factory, serviceScopeFactory, logger, cancellationToken).ConfigureAwait(false);
        }

        _bootCheck = Task.Run(() => CheckInstancesOnceServingAsync(_stopping.Token), CancellationToken.None);
    }

    private async Task RestoreArtifactsAsync(CancellationToken stopping)
    {
        try
        {
            var restored = await artifactBootReconciler.ReconcileAsync(stopping).ConfigureAwait(false);
            if (restored > 0)
                LogSelfHealRestoredArtifacts(logger, restored);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plugin self-heal pass failed; continuing boot with whatever artifacts are already on disk.");
        }
    }

    private async Task CheckInstancesOnceServingAsync(CancellationToken stopping)
    {
        try
        {
            await RestoreArtifactsAsync(stopping).ConfigureAwait(false);

            if (replicaPhase.Current != ReplicaPhase.Serving)
                logger.LogInformation("The enabled plugin instances are checked once this replica serves.");

            var seen = replicaPhase.Current;
            while (seen != ReplicaPhase.Serving)
                seen = await replicaPhase.WaitForChangeAsync(seen, stopping).ConfigureAwait(false);

            var enabledInstances = await instanceRows.LoadEnabledAsync(stopping).ConfigureAwait(false);

            LogCheckingEnabledPluginInstances(logger, enabledInstances.Count);

            foreach (var (instanceId, _) in enabledInstances.Where(instance => !pluginInstanceManager.IsSupervised(instance.Id)))
                await RefuseAsync(instanceId, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            logger.LogInformation("This replica stopped before it had checked its enabled plugin instances.");
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Checking the enabled plugin instances failed; the next change of a plugin instance checks them again.");
        }

        startupState.MarkSettled();
    }

    private async Task RefuseAsync(Guid instanceId, CancellationToken stopping)
    {
        try
        {
            await pluginInstanceManager.StartInstanceAsync(instanceId, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plugin instance {InstanceId} cannot run. Continuing.", instanceId);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _bootCheck.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin self-heal: restored {Count} installed custom-plugin artifact(s) to local storage on boot.")]
    private static partial void LogSelfHealRestoredArtifacts(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checking {Count} enabled plugin instances.")]
    private static partial void LogCheckingEnabledPluginInstances(ILogger logger, int count);
}
