using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions.Reload;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceDrain(PluginInstanceManager owner, Guid instanceId, string pluginTypeId)
{
    private const string CaptureOverBudget = "drain capture exceeded its budget";

    private static TimeSpan Budget => PluginInstanceManager.DrainCaptureBudget;

    private ILogger Logger => owner.Logger;

    internal async Task<byte[]?> CaptureAsync(string? runningVersion, IPluginDrainable drainable, CancellationToken cancellationToken)
    {
        using var captureCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        captureCts.CancelAfter(Budget);
        try
        {
            var captureTask = drainable.CaptureStateAsync(captureCts.Token);
            var delayTask = Task.Delay(Budget, cancellationToken);
            var winner = await Task.WhenAny(captureTask, delayTask);
            cancellationToken.ThrowIfCancellationRequested();
            if (winner != captureTask)
            {
                await AbandonOverBudgetCaptureAsync(runningVersion, captureTask, cancellationToken);
                return null;
            }
            return await captureTask;
        }
        catch (OperationCanceledException) when (captureCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await RecordCooperativeCancellationAsync(runningVersion, cancellationToken);
            return null;
        }
        catch (Exception ex) when (!owner.IsCallerCancellation(ex, cancellationToken))
        {
            Logger.LogWarning(ex, "Drain CaptureStateAsync threw for {InstanceId}; reload will proceed without drain.", instanceId);
            RecordOccurrence(runningVersion, $"drain capture threw: {ex.Message}");
            using var auditScope = owner.ScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(new AuditEntry(
                null,
                PluginInstanceManager.DrainFailedAction,
                PluginInstanceManager.PluginInstanceEntityType,
                instanceId,
                new { instanceId, pluginTypeId, reason = "exception", exceptionType = ex.GetType().Name }), cancellationToken);
            return null;
        }
    }

    private async Task AbandonOverBudgetCaptureAsync(string? runningVersion, Task<byte[]?> captureTask, CancellationToken cancellationToken)
    {
        RecordOccurrence(runningVersion, CaptureOverBudget);
        Logger.LogWarning(
            "Drain CaptureStateAsync exceeded {Budget}s for {InstanceId} ({PluginTypeId}); reload will proceed without drain.",
            Budget.TotalSeconds, instanceId, pluginTypeId);
        using (var auditScope = owner.ScopeFactory.CreateScope())
        {
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(new AuditEntry(
                null,
                PluginInstanceManager.DrainFailedAction,
                PluginInstanceManager.PluginInstanceEntityType,
                instanceId,
                new { instanceId, pluginTypeId, reason = "timeout", budgetSeconds = Budget.TotalSeconds }), cancellationToken);
        }
        _ = captureTask.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                Logger.LogWarning(t.Exception?.GetBaseException(),
                    "Abandoned drain capture for {InstanceId} eventually faulted.", instanceId);
            }
        }, TaskScheduler.Default);
    }

    private async Task RecordCooperativeCancellationAsync(string? runningVersion, CancellationToken cancellationToken)
    {
        Logger.LogWarning("Drain CaptureStateAsync observed cooperative cancellation for {InstanceId}.", instanceId);
        RecordOccurrence(runningVersion, CaptureOverBudget);
        using var auditScope = owner.ScopeFactory.CreateScope();
        var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await auditWriter.WriteAsync(new AuditEntry(
            null,
            PluginInstanceManager.DrainFailedAction,
            PluginInstanceManager.PluginInstanceEntityType,
            instanceId,
            new { instanceId, pluginTypeId, reason = "timeout", budgetSeconds = Budget.TotalSeconds }), cancellationToken);
    }

    internal async Task RestoreAsync(IPluginDrainable drainable, byte[] drainedState, string? version, CancellationToken cancellationToken)
    {
        Exception? restoreFailure = null;
        try
        {
            await drainable.RestoreStateAsync(drainedState, cancellationToken);
        }
        catch (Exception restoreEx)
        {
            restoreFailure = restoreEx;
            Logger.LogWarning(restoreEx, "Drain RestoreStateAsync threw for {InstanceId}; continuing without restored state.", instanceId);
            if (!owner.IsCallerCancellation(restoreEx, cancellationToken))
            {
                owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), version,
                    $"restoring the drained state failed: {restoreEx.Message}");
            }
        }

        await TryWriteAuditAsync(restoreFailure is null
            ? new AuditEntry(null, "plugin.drain.succeeded", PluginInstanceManager.PluginInstanceEntityType, instanceId,
                new { instanceId, pluginTypeId, bytes = drainedState.Length })
            : new AuditEntry(null, PluginInstanceManager.DrainFailedAction, PluginInstanceManager.PluginInstanceEntityType, instanceId,
                new { instanceId, pluginTypeId, reason = "restore_exception", exceptionType = restoreFailure.GetType().Name }),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task TryWriteAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            using var auditScope = owner.ScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Writing the {Action} audit entry for {InstanceId} failed.", entry.Action, entry.EntityId);
        }
    }

    private void RecordOccurrence(string? runningVersion, string reason) =>
        owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), runningVersion, reason);
}
