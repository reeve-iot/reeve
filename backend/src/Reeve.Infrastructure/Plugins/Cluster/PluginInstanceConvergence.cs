using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginInstanceConvergence
{
    Task RunAsync(IGeneration generation, long readSeq, bool membershipChanged, CancellationToken superseded);
}

internal interface IPluginInstanceStarter
{
    IReadOnlyList<Guid> SelectInstancesNeedingRecovery(IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances);

    bool TryRequestStart(Guid instanceId, out Task<PluginInstanceManager.LaneAnswer> completion);
}

internal sealed partial class PluginInstanceConvergence(
    IClusterGenerations generations,
    IPluginInstanceRowReconciler rowReconciler,
    IPluginInstanceStarter starter,
    PluginRuntimeRecords runtimeRecords,
    ISafeModeState safeMode,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginInstanceConvergence> logger,
    IHostApplicationLifetime lifetime) : IPluginInstanceConvergence
{
    public const string AggregateType = "plugin_instance";

    public async Task RunAsync(IGeneration generation, long readSeq, bool membershipChanged, CancellationToken superseded)
    {
        if (safeMode.IsActive)
        {
            LogPluginInstanceConvergenceSafeMode(logger, generation.Head);
            return;
        }

        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;

            if (membershipChanged)
                runtimeRecords.NoteTargetableMayHaveChanged();

            var state = generation.Get<PluginInstanceState>(AggregateType);
            await DeferredWorkRetry.RunAsync(_ => WalkAsync(state, readSeq, interrupted.Token), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> WalkAsync(PluginInstanceState state, long readSeq, CancellationToken interrupted)
    {
        var retry = false;
        bool StillCurrent(Guid id) =>
            generations.Current is { } current
            && ReferenceEquals(current.Get<PluginInstanceState>(AggregateType).KeyState(id), state.KeyState(id));

        var outcome = await rowReconciler.ReconcileFromStateAsync(state, readSeq, StillCurrent, interrupted).ConfigureAwait(false);
        retry |= outcome.Failed > 0;

        var enabled = state.Rows.Where(row => row.Value.IsEnabled).Select(row => (row.Key, row.Value.PluginTypeId)).ToList();
        var needingStart = starter.SelectInstancesNeedingRecovery(enabled);
        if (needingStart.Count == 0)
            return retry;
        foreach (var id in needingStart)
        {
            if (!StillCurrent(id))
                continue;
            try
            {
                if (starter.TryRequestStart(id, out var completion))
                    _ = ObserveStartAsync(id, completion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                retry = true;
                logger.LogWarning(ex, "Plugin instance convergence: requesting the start of instance {InstanceId} failed; trying again later.", id);
            }
        }

        return retry;
    }

    private async Task ObserveStartAsync(Guid instanceId, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            if (answer.Result is CallResult.Failed { AwayPoolId: null })
            {
                logger.LogWarning(
                    answer.Failure?.SourceException,
                    "Plugin instance {InstanceId} did not start on its committed row; the recovery sweep tries again.", instanceId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId} did not start on its committed row; the recovery sweep tries again.", instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance convergence: safe mode is active, so generation head {Head} is not applied.")]
    private static partial void LogPluginInstanceConvergenceSafeMode(ILogger logger, long head);
}
