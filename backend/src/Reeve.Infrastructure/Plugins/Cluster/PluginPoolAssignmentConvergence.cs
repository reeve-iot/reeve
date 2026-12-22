using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginPoolAssignmentConvergence
{
    Task<bool> RunAsync(CancellationToken superseded);
}

internal sealed partial class PluginPoolAssignmentConvergence(
    AutomationTriggerReloader triggerReloader,
    IPoolTypeReleases releases,
    IPooledPartsPlacement parts,
    PluginRuntimeRecords runtimeRecords,
    ILogger<PluginPoolAssignmentConvergence> logger) : IPluginPoolAssignmentConvergence
{
    public async Task<bool> RunAsync(CancellationToken superseded)
    {
        if (!await runtimeRecords.WaitForBootAsync(superseded).ConfigureAwait(false))
            return true;

        try
        {
            triggerReloader.RequestSyncHere();
            await releases.ReleaseOutsideAssignedPoolAsync(parts.Types().Select(type => type.PluginTypeId), superseded).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMovingInstancesFailed(logger, ex);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin pool assignment convergence: moving the plugin instances onto the pools of their types failed; trying again later.")]
    private static partial void LogMovingInstancesFailed(ILogger logger, Exception exception);
}
