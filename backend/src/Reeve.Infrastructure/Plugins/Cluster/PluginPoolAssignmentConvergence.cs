using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginPoolAssignmentConvergence
{
    Task RunAsync(CancellationToken superseded);
}

internal sealed class PluginPoolAssignmentConvergence(
    IMisplacedScopes scopes,
    IRunningPluginPools instances,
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
            logger.LogDebug("Plugin pool assignment convergence: safe mode is active, so nothing is moved.");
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
            var requested = await RequestMovesAsync(interrupted).ConfigureAwait(false);
            await Task.WhenAll(requested.Select(move => ObserveAsync(move.Instance, move.Completion, interrupted))).ConfigureAwait(false);
            var left = instances.Misplaced();
            if (left.Count == 0)
                return false;

            logger.LogWarning(
                "Plugin pool assignment convergence: {Count} plugin instance(s) still run in another pool than the one their type is assigned to ({Instances}); trying again later.",
                left.Count,
                string.Join("; ", left.Select(instance =>
                    $"instance {instance.InstanceId} of '{instance.PluginTypeId}' runs in pool '{instance.PoolId}' and is assigned to pool '{instance.AssignedPoolId}'")));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Plugin pool assignment convergence: moving the plugin instances onto the pools of their types failed; trying again later.");
            return true;
        }
    }

    private async Task<List<(MisplacedInstance Instance, Task<PluginInstanceManager.LaneAnswer> Completion)>> RequestMovesAsync(
        CancellationToken interrupted)
    {
        await passLock.WaitAsync(interrupted).ConfigureAwait(false);
        try
        {
            await scopes.EndMisplacedAsync(interrupted).ConfigureAwait(false);
            List<(MisplacedInstance, Task<PluginInstanceManager.LaneAnswer>)> requested = [];
            foreach (var instance in instances.Misplaced())
            {
                instances.TryRequestReloadForPool(instance.InstanceId, instance.AssignedPoolId, out var completion);
                requested.Add((instance, completion));
            }

            return requested;
        }
        finally
        {
            passLock.Release();
        }
    }

    private async Task ObserveAsync(MisplacedInstance instance, Task<PluginInstanceManager.LaneAnswer> completion, CancellationToken interrupted)
    {
        try
        {
            var answer = await completion.WaitAsync(interrupted).ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok ok:
                    logger.LogInformation(
                        "Moved plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' ({Version}).",
                        instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId, ok.Version);
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                    logger.LogDebug(
                        "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' was cancelled.",
                        instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId);
                    break;
                default:
                    logger.LogWarning(
                        "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' ended with {Result}.",
                        instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId, Describe(answer.Result));
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex, "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' failed.",
                instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId);
        }
    }

    private static string Describe(CallResult result) =>
        result is CallResult.Failed failed ? $"a failure ({failed.Reason})" : $"the result {result.GetType().Name}";
}
