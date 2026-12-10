using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginHostedService(
    IPluginInstanceManager pluginInstanceManager,
    PluginRegistry pluginRegistry,
    Reeve.Infrastructure.Plugins.Wasm.WasmBootRegistrationActivator wasmBootActivator,
    PluginArtifactBootReconciler artifactBootReconciler,
    PluginOrphanArtifactBootReporter orphanArtifactReporter,
    IServiceScopeFactory serviceScopeFactory,
    IPluginInstanceRowStore instanceRows,
    ISafeModeState safeModeState,
    PluginStartupState startupState,
    IReplicaPhase replicaPhase,
    TimeProvider timeProvider,
    ILogger<PluginHostedService> logger) : IHostedService
{
    private static readonly TimeSpan StartWait = PluginInstanceManager.LifecycleCallBudget;

    internal const int DefaultStartParallelism = 4;

    internal int StartParallelism { get; init; } = DefaultStartParallelism;

    private readonly CancellationTokenSource _stopping = new();
    private Task _bootStart = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogWarning("Safe mode is active. Skipping plugin instance loading.");
            startupState.MarkSettled();
            return;
        }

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

        var wasmScan = new Reeve.Infrastructure.Plugins.Wasm.WasmBootScan();
        try
        {
            wasmScan = await wasmBootActivator.ActivateAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not PluginRecordsUnreadableException)
        {
            logger.LogError(ex, "WASM boot registration failed; continuing with native plugins only.");
        }

        foreach (var factory in pluginRegistry.GetAll().Where(factory => factory is not Reeve.Infrastructure.Plugins.Wasm.WasmPluginFactoryProxy))
        {
            await PluginSensitiveConfigMigrationPass.RunFactoryBestEffortAsync(
                factory, serviceScopeFactory, logger, cancellationToken).ConfigureAwait(false);
        }

        _bootStart = Task.Run(() => StartInstancesOnceServingAsync(wasmScan, _stopping.Token), CancellationToken.None);
    }

    private async Task RestoreArtifactsAsync(Reeve.Infrastructure.Plugins.Wasm.WasmBootScan wasmScan, CancellationToken stopping)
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

        try
        {
            await wasmBootActivator.RegisterAfterRestoreAsync(wasmScan, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "WASM registration after the artifact restore failed; the types it missed stay unloaded.");
        }
    }

    private async Task StartInstancesOnceServingAsync(Reeve.Infrastructure.Plugins.Wasm.WasmBootScan wasmScan, CancellationToken stopping)
    {
        try
        {
            await RestoreArtifactsAsync(wasmScan, stopping).ConfigureAwait(false);

            if (replicaPhase.Current != ReplicaPhase.Serving)
                logger.LogInformation("Plugin instances start once this replica serves; none has started yet.");

            var seen = replicaPhase.Current;
            while (seen != ReplicaPhase.Serving)
                seen = await replicaPhase.WaitForChangeAsync(seen, stopping).ConfigureAwait(false);

            var enabledInstances = await instanceRows.LoadEnabledAsync(stopping).ConfigureAwait(false);

            LogStartingEnabledPluginInstances(logger, enabledInstances.Count);

            using var slots = new SemaphoreSlim(StartParallelism);
            await Task.WhenAll(enabledInstances.Select(instance => StartInSlotAsync(slots, instance.Id, instance.PluginTypeId, stopping)))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            logger.LogInformation("This replica stopped before its plugin start pass finished; the instances not started yet were left.");
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The plugin start pass failed before it began; the recovery sweep starts the enabled instances.");
        }

        startupState.MarkSettled();
    }

    private async Task StartInSlotAsync(SemaphoreSlim slots, Guid instanceId, string pluginTypeId, CancellationToken stopping)
    {
        await slots.WaitAsync(stopping).ConfigureAwait(false);
        try
        {
            await StartOneAsync(instanceId, pluginTypeId, stopping).ConfigureAwait(false);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task StartOneAsync(Guid instanceId, string pluginTypeId, CancellationToken stopping)
    {
        var start = Task.CompletedTask;
        try
        {
            start = pluginInstanceManager.StartInstanceAsync(instanceId, stopping);
            await start.WaitAsync(StartWait, timeProvider, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException) when (!start.IsCompleted)
        {
            startupState.AddOverdueStart(new OverdueStart(instanceId, pluginTypeId, StartWait), start);
            _ = start.ContinueWith(task =>
            {
                startupState.RemoveOverdueStart(instanceId);
                _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            logger.LogWarning(
                "Plugin instance {InstanceId} is still starting after {Seconds}s; the boot pass goes on without waiting for it and the start keeps running.",
                instanceId, StartWait.TotalSeconds);
        }
        catch (Exception ex)
        {
            var failure = ex is TimeoutException && start.IsCompleted ? start.Exception?.GetBaseException() : ex;
            if (failure is not null)
            {
                var level = failure is Pools.Pooled.PooledPluginCallException { AwayPoolId: not null } ? LogLevel.Debug : LogLevel.Error;
                if (logger.IsEnabled(level))
                    logger.Log(level, failure, "Failed to start plugin instance {InstanceId} during startup. Continuing.", instanceId);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            return;
        }
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _bootStart.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The shutdown token ended before the plugin start pass did; stopping the plugin instances anyway.");
        }

        logger.LogInformation("Stopping all plugin instances.");
        await pluginInstanceManager.StopAllAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin self-heal: restored {Count} installed custom-plugin artifact(s) to local storage on boot.")]
    private static partial void LogSelfHealRestoredArtifacts(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Starting {Count} enabled plugin instances.")]
    private static partial void LogStartingEnabledPluginInstances(ILogger logger, int count);
}
