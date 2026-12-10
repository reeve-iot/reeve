using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceRowReconciler
{
    Task<PluginInstanceRowOutcome> ReconcileFromStateAsync(
        PluginInstanceState state, long readSeq, Func<Guid, bool> stillCurrent, CancellationToken cancellationToken);
}

public readonly record struct PluginInstanceRowOutcome(int Acted, int Failed = 0);

internal readonly record struct RunningInstanceRevision(Guid InstanceId, long ReadSeq, long ConfigRevision);

public readonly record struct PluginInstanceRow(string PluginTypeId, bool IsEnabled, long ConfigRevision);

public sealed record StandingPluginFault(Guid InstanceId, string PluginTypeId, string Message, string? AwayPoolId);

internal readonly record struct StandingFault(string PluginTypeId, string ErrorMessage, string? AwayPoolId = null);

public interface IPluginFaultSnapshot
{
    IReadOnlyList<Reeve.Application.ReplicaStatus.FaultedPluginStatus> Faulted();

    IReadOnlyList<StandingPluginFault> StandingFaults();

    IReadOnlyList<Reeve.Application.ReplicaStatus.SecretWaitStatus> WaitingForSecret();

    Task<IReadOnlyList<Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus>> HealthAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Reeve.Application.ReplicaStatus.PluginInstanceHealthStatus>> HealthOfAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken);
}

internal interface IRunningPluginInstances
{
    long NextReadSequence();

    IReadOnlyList<RunningInstanceRevision> RunningRevisions();

    IReadOnlyCollection<Guid> FaultedNotRunning();

    IReadOnlyCollection<Guid> PendingStarts();

    bool TryRequestStopIfStale(Guid instanceId, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion);

    bool TryRequestRestartIfBehind(Guid instanceId, long storedRevision, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion);

    void RequestForget(Guid instanceId);
}

public interface IPluginInstanceRowStore
{
    Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct);

    Task<PluginInstanceRow?> LoadForStartAsync(Guid id, Reeve.Cluster.IGeneration? generation, CancellationToken ct);
}

internal sealed class GenerationPluginInstanceRowStore(IPluginGenerationGuard guard) : IPluginInstanceRowStore
{
    public Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(Guid Id, string PluginTypeId)>>(guard.BeginBuild() is { } generation
            ? generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows
                .Where(row => row.Value.IsEnabled).Select(row => (row.Key, row.Value.PluginTypeId)).ToList()
            : []);

    public Task<PluginInstanceRow?> LoadForStartAsync(Guid id, Reeve.Cluster.IGeneration? generation, CancellationToken ct)
    {
        if (generation is null)
            throw new InvalidOperationException("A plugin instance start has no committed generation to build from.");
        return Task.FromResult(generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.TryGetValue(id, out var row)
            ? (PluginInstanceRow?)new PluginInstanceRow(row.PluginTypeId, row.IsEnabled, row.ConfigRevision)
            : null);
    }
}

internal static class PluginInstanceConfigRevision
{
    // PluginManagementService appends plugin_instance in the same transaction
    public static Task AdvanceAsync(ReeveDbContext db, Guid id, CancellationToken ct) =>
        db.PluginInstances
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ConfigRevision, p => p.ConfigRevision + 1), ct);
}

internal sealed partial class PluginInstanceRowReconciler(
    IRunningPluginInstances instances,
    ILogger<PluginInstanceRowReconciler> logger) : IPluginInstanceRowReconciler
{
    private readonly SemaphoreSlim passLock = new(1, 1);

    public async Task<PluginInstanceRowOutcome> ReconcileFromStateAsync(
        PluginInstanceState state, long readSeq, Func<Guid, bool> stillCurrent, CancellationToken cancellationToken)
    {
        await passLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = instances.PendingStarts();
            var candidates = pending.Concat(instances.RunningRevisions().Select(revision => revision.InstanceId))
                .Concat(instances.FaultedNotRunning()).Distinct().ToList();

            var acted = 0;
            var failed = 0;
            foreach (var id in candidates)
            {
                try
                {
                    if (!stillCurrent(id))
                        continue;

                    var row = state.KeyState(id);
                    if (ReferenceEquals(row, PluginInstanceRowState.Gone))
                    {
                        if (instances.TryRequestStopIfStale(id, readSeq, out var stop))
                        {
                            acted++;
                            _ = ObserveStopAsync(id, stop);
                        }
                        instances.RequestForget(id);
                        continue;
                    }

                    if (!row.IsEnabled)
                    {
                        if (instances.TryRequestStopIfStale(id, readSeq, out var stop))
                        {
                            acted++;
                            _ = ObserveStopAsync(id, stop);
                        }
                        continue;
                    }

                    if (instances.TryRequestRestartIfBehind(id, row.ConfigRevision, readSeq, out var restart))
                    {
                        acted++;
                        _ = ObserveRestartAsync(id, row.ConfigRevision, restart);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Re-checking plugin instance {InstanceId} against its row failed.", id);
                }
            }

            return new PluginInstanceRowOutcome(acted, failed);
        }
        finally
        {
            passLock.Release();
        }
    }

    private async Task ObserveStopAsync(Guid instanceId, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            var result = answer.Result;
            if (result is CallResult.Stopped)
                LogStoppedForDisabledRow(logger, instanceId);
            else if (result is CallResult.Cancelled or CallResult.Refused { Kind: RefusalKind.Stopping })
                LogStopForDisabledRowCancelled(logger, instanceId);
            else if (result is CallResult.Failed or CallResult.FailedToStop)
                logger.LogWarning(answer.Failure?.SourceException,
                    "Stopping plugin instance {InstanceId} for a disabled or gone row failed ({Result}).", instanceId, result);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Stopping plugin instance {InstanceId} for a disabled or gone row failed.", instanceId); }
    }

    private async Task ObserveRestartAsync(Guid instanceId, long revision, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok:
                    LogRestartedPluginInstanceConfigRevision(logger, instanceId, revision);
                    break;
                case CallResult.NotApplicable:
                case CallResult.Gone:
                case CallResult.NotStarted:
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                    LogConfigRestartCancelled(logger, instanceId);
                    break;
                default:
                    WarnAboutFailedRestart(instanceId, answer.Result);
                    break;
            }
        }
        catch (Exception ex) { logger.LogWarning(ex, "Re-checking plugin instance {InstanceId} against its row failed.", instanceId); }
    }

    private void WarnAboutFailedRestart(Guid instanceId, CallResult result) =>
        logger.LogWarning(
            "Restarting plugin instance {InstanceId} after a configuration change failed once it was stopped "
            + "({Result}); recovery restarts it.",
            instanceId, result);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped plugin instance {InstanceId}: its row is disabled or gone.")]
    private static partial void LogStoppedForDisabledRow(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stop of plugin instance {InstanceId} for a disabled or gone row was cancelled.")]
    private static partial void LogStopForDisabledRowCancelled(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted plugin instance {InstanceId} on config revision {Revision}.")]
    private static partial void LogRestartedPluginInstanceConfigRevision(ILogger logger, Guid instanceId, long revision);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Restart of plugin instance {InstanceId} for a config change was cancelled.")]
    private static partial void LogConfigRestartCancelled(ILogger logger, Guid instanceId);
}
