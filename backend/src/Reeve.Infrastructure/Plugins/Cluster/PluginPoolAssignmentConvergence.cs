using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginPoolAssignmentConvergence
{
    Task RunAsync(CancellationToken superseded);

}

internal sealed partial class PluginPoolAssignmentConvergence(
    AutomationTriggerReloader triggerReloader,
    IPoolTypeReleases releases,
    IPooledPartsPlacement parts,
    PluginRuntimeRecords runtimeRecords,
    ISafeModeState safeMode,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginPoolAssignmentConvergence> logger,
    IHostApplicationLifetime lifetime) : IPluginPoolAssignmentConvergence
{
    private readonly SemaphoreSlim passLock = new(1, 1);
    public async Task RunAsync(CancellationToken superseded)
    {
        if (safeMode.IsActive)
        {
            LogSafeModeNothingMoved(logger);
            return;
        }

        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;

            await DeferredWorkRetry.RunAsync(_ => WalkAsync(interrupted.Token), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> WalkAsync(CancellationToken interrupted)
    {
        interrupted.ThrowIfCancellationRequested();
        try
        {
            await passLock.WaitAsync(interrupted).ConfigureAwait(false);
            try
            {
                triggerReloader.RequestSyncHere();
                await releases.ReleaseOutsideAssignedPoolAsync(parts.Types().Select(type => type.PluginTypeId), interrupted).ConfigureAwait(false);
            }
            finally
            {
                passLock.Release();
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMovingInstancesFailed(logger, ex);
            return true;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin pool assignment convergence: safe mode is active, so nothing is moved.")]
    private static partial void LogSafeModeNothingMoved(ILogger logger);


    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin pool assignment convergence: moving the plugin instances onto the pools of their types failed; trying again later.")]
    private static partial void LogMovingInstancesFailed(ILogger logger, Exception exception);

}
