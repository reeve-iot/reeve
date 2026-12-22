using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginInstanceManager
{
    private readonly record struct CallExit(CallResult Result, Exception? Failure = null);

    private bool IsStopping => runtimeRecords.IsStopping || StoppingToken.IsCancellationRequested;

    public async Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Deliver(await StartAsync(instanceId, cancellationToken).ConfigureAwait(false));

    public Task<CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        AnswerAsync(StartAsync, instanceId, cancellationToken);

    public async Task ReloadPluginInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Deliver(await ReloadAsync(instanceId, cancellationToken).ConfigureAwait(false));

    public Task<CallResult> ReloadPluginInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        AnswerAsync(ReloadAsync, instanceId, cancellationToken);

    public async Task RestartInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Deliver(pooledInstances.Owns(instanceId)
            ? await ReloadAsync(instanceId, cancellationToken).ConfigureAwait(false)
            : await StartAsync(instanceId, cancellationToken).ConfigureAwait(false));

    public async Task StopInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Deliver(await StopAsync(instanceId, cancellationToken).ConfigureAwait(false));

    public async Task ForgetInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        ClearRefusal(instanceId);
        secretWaits.Clear(instanceId);
        await WorkloadIngestion.ForgetAsync(instanceId).ConfigureAwait(false);
        runtimeRecords.Remove(instanceId);
    }

    private static void Deliver(CallExit exit)
    {
        if (exit.Failure is { } failure)
            ExceptionDispatchInfo.Throw(failure);
    }

    private async Task<CallResult> AnswerAsync(
        Func<Guid, CancellationToken, Task<CallExit>> call, Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            var exit = await call(instanceId, cancellationToken).ConfigureAwait(false);
            return IsStopping && exit.Result is not CallResult.Ok ? new CallResult.Refused(RefusalKind.Stopping) : exit.Result;
        }
        catch (OperationCanceledException) when (IsStopping)
        {
            return new CallResult.Refused(RefusalKind.Stopping);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CallResult.Cancelled();
        }
    }

    private async Task<CallExit> StartAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, StoppingToken);
        linked.Token.ThrowIfCancellationRequested();
        if (!pooledInstances.Owns(instanceId))
            return await RefuseAsync(instanceId, linked.Token).ConfigureAwait(false);

        ClearRefusal(instanceId);
        pooledInstances.Ensure();
        return await pooledInstances.WhenStartedAsync(instanceId, PluginLifecycleCall.Budget, linked.Token).ConfigureAwait(false) switch
        {
            PooledStart.Running => new CallExit(new CallResult.Ok(null)),
            PooledStart.Failed failed => Failed(PoolOperationKind.Start, failed.Fault.Message, new InvalidOperationException(failed.Fault.Message)),
            PooledStart.Unconfirmed => StartUnconfirmed(instanceId),
            var other => throw new InvalidOperationException($"The pooled start {other.GetType().Name} is not a known case."),
        };
    }

    private async Task<CallExit> ReloadAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, StoppingToken);
        linked.Token.ThrowIfCancellationRequested();
        if (!pooledInstances.Owns(instanceId))
            return NotRunning(instanceId);

        pooledInstances.Ensure();
        return ExitOf(
            instanceId,
            await pooledInstances.OperateAsync(instanceId, PoolOperationKind.Reload, linked.Token).ConfigureAwait(false),
            PoolOperationKind.Reload);
    }

    private async Task<CallExit> StopAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!pooledInstances.Owns(instanceId))
        {
            await RetireRefusedAsync(instanceId).ConfigureAwait(false);
            return new CallExit(new CallResult.Stopped());
        }

        pooledInstances.Ensure();
        return ExitOf(
            instanceId,
            await pooledInstances.OperateAsync(instanceId, PoolOperationKind.Stop, cancellationToken).ConfigureAwait(false),
            PoolOperationKind.Stop);
    }

    private static CallExit StartUnconfirmed(Guid instanceId)
    {
        var reason = $"Plugin instance {instanceId} did not run in its pool within {PluginLifecycleCall.Budget.TotalSeconds:0} seconds; its pool supervisor carries on.";
        return Failed(PoolOperationKind.Start, reason, new PluginOperationUnconfirmedException(reason));
    }

    private static CallExit ExitOf(Guid instanceId, PoolOperation answer, PoolOperationKind kind) => (answer, kind) switch
    {
        (PoolOperation.Accepted or PoolOperation.NotPlaced, PoolOperationKind.Stop) => new CallExit(new CallResult.Stopped()),
        (PoolOperation.Accepted, _) => new CallExit(new CallResult.Ok(null)),
        (PoolOperation.Refused { Code: OperatorCodes.NotRunning }, _) => NotRunning(instanceId),
        (PoolOperation.Refused refused, PoolOperationKind.Stop) => Failed(kind, refused.Message, new PluginOperationUnconfirmedException(refused.Message)),
        (PoolOperation.Refused refused, _) => Failed(kind, refused.Message, new InvalidOperationException(refused.Message)),
        (PoolOperation.Unconfirmed unconfirmed, _) => Failed(kind, unconfirmed.Reason, new PluginOperationUnconfirmedException(unconfirmed.Reason)),
        (PoolOperation.NotPlaced notPlaced, _) => Failed(kind, notPlaced.Reason, new InvalidOperationException(notPlaced.Reason)),
        (PoolOperation.Unreachable unreachable, _) => Failed(kind, unreachable.Reason, new PluginPoolUnreachableException(unreachable.Reason)),
        _ => throw new InvalidOperationException($"The pool operation answer {answer.GetType().Name} is not a known case."),
    };

    private static CallExit NotRunning(Guid instanceId) =>
        new(new CallResult.Gone(), new PluginInstanceNotRunningException(instanceId));

    private static CallExit Failed(PoolOperationKind kind, string reason, Exception failure) => new(
        kind == PoolOperationKind.Stop ? new CallResult.FailedToStop(reason, null) : new CallResult.Failed(reason, null), failure);

    async Task IPluginInstanceRefusals.SettleAsync(
        IReadOnlyDictionary<Guid, Cluster.PluginInstanceRowState> rows, CancellationToken cancellationToken)
    {
        foreach (var instanceId in refusedInstances.Keys.Concat(secretWaits.InstanceIds).Distinct().ToArray())
        {
            if (!rows.TryGetValue(instanceId, out var row))
                await ForgetInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            else if (!row.IsEnabled && refusedInstances.ContainsKey(instanceId))
                await RetireRefusedAsync(instanceId).ConfigureAwait(false);
            else if (!row.IsEnabled)
                secretWaits.Clear(instanceId);
        }

        foreach (var (instanceId, _) in rows.Where(row => row.Value.IsEnabled))
        {
            if (pooledInstances.Owns(instanceId))
                ClearRefusal(instanceId);
            else
                await RefuseAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CallExit> RefuseAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var row = await instanceRows.LoadForStartAsync(instanceId, generationGuard.BeginBuild(), cancellationToken).ConfigureAwait(false);
        if (row is not { } instance)
        {
            await ForgetInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return new CallExit(new CallResult.NotStarted(NotStartedReason.RowGone));
        }

        if (!instance.IsEnabled)
        {
            await RetireRefusedAsync(instanceId).ConfigureAwait(false);
            return new CallExit(new CallResult.NotStarted(NotStartedReason.RowDisabled));
        }

        var pluginTypeId = instance.PluginTypeId;
        if (pluginRegistry.IsInstanceless(pluginTypeId))
        {
            LogSkippedRegistrationOnlyType(logger, instanceId, pluginTypeId);
            ClearRefusal(instanceId);
            runtimeRecords.Remove(instanceId);
            return new CallExit(new CallResult.NotApplicable());
        }

        if (PluginReleaseManifest.IsReservedPluginTypeId(pluginTypeId))
            return RefuseReservedType(instanceId, pluginTypeId);

        if (pluginRegistry.FindRegistered(pluginTypeId)?.Factory is PooledPluginFactory)
        {
            pooledInstances.Ensure();
            return new CallExit(new CallResult.NotApplicable());
        }

        return ResolveAssemblyPathAndPin(pluginTypeId) switch
        {
            PluginAssemblyPathSelection.Refused refused => await RefuseEntryAsync(instanceId, pluginTypeId, refused, cancellationToken).ConfigureAwait(false),
            PluginAssemblyPathSelection.Resolved resolved => RefuseResolved(instanceId, pluginTypeId, resolved),
            _ => RefuseNotLoaded(instanceId, pluginTypeId),
        };
    }

    private CallExit RefuseReservedType(Guid instanceId, string pluginTypeId)
    {
        const string code = "reserved_plugin_type_id";
        if (RecordRefusal(instanceId, pluginTypeId, null, code, code))
        {
            logger.LogError(
                "Plugin instance {InstanceId} NOT started: its plugin type '{PluginTypeId}' is reserved "
                + "(an api/plugins route segment or the platform's own plugin type id). Uninstall it and "
                + "re-install the plugin under a different plugin type id.",
                instanceId, pluginTypeId);
        }

        return new CallExit(new CallResult.Failed(code, null));
    }

    private async Task<CallExit> RefuseEntryAsync(
        Guid instanceId, string pluginTypeId, PluginAssemblyPathSelection.Refused refused, CancellationToken cancellationToken)
    {
        var (code, reason) = DescribeEntryRefusal(refused.Reason);
        if (refused.Reason.UpgradeHostCures)
            MarkHostUpgradeRequired(instanceId, reason);
        if (RecordRefusal(instanceId, pluginTypeId, refused.Pin, reason, code))
        {
            using var scope = serviceScopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(
                new AuditEntry(null, "plugin.load.rejected", PluginInstanceEntityType, instanceId,
                    new { instanceId, pluginTypeId, reason = code, requiredRuntimeMajor = refused.Reason.RequiredRuntimeMajor }),
                cancellationToken).ConfigureAwait(false);
        }

        return new CallExit(new CallResult.Failed(reason, refused.Pin) { RepeatsOnBoot = true, UpgradeHostCures = refused.Reason.UpgradeHostCures });
    }

    private CallExit RefuseResolved(Guid instanceId, string pluginTypeId, PluginAssemblyPathSelection.Resolved resolved)
    {
        if (SelectNativeType(instanceId, pluginTypeId, resolved.Path) is PooledTypeSelection.Refused refusal)
        {
            if (refusal.UpgradeHostCures)
                MarkHostUpgradeRequired(instanceId, refusal.Problem);
            RecordRefusal(instanceId, pluginTypeId, resolved.Pin, refusal.Problem, refusal.Occurrence);
            return new CallExit(CallResult.Failed.Refusal(refusal.Problem, resolved.Pin, refusal.RepeatsOnBoot, refusal.UpgradeHostCures));
        }

        var unplaced = PooledCallFailures.TypeUnplacedText(pluginTypeId);
        RecordRefusal(instanceId, pluginTypeId, resolved.Pin, unplaced, unplaced);
        return new CallExit(new CallResult.Failed(unplaced, resolved.Pin));
    }

    private CallExit RefuseNotLoaded(Guid instanceId, string pluginTypeId)
    {
        var reason = NotLoadedText(pluginTypeId);
        RecordRefusal(instanceId, pluginTypeId, null, reason, reason);
        return new CallExit(new CallResult.Failed(reason, null), new InvalidOperationException(reason));
    }

    private bool RecordRefusal(Guid instanceId, string pluginTypeId, string? version, string reason, string occurrence)
    {
        if (pooledInstances.Owns(instanceId))
            return false;

        if (!refusedInstances.TryAdd(instanceId, 0)
            && faultedPlugins.TryGetValue(instanceId, out var standing) && standing.ErrorMessage == reason)
        {
            return false;
        }

        faultedPlugins[instanceId] = new StandingFault(pluginTypeId, reason);
        runtimeRecords.SetFinal(instanceId, pluginTypeId, version, InstanceStatus.Faulted);
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), version, occurrence);
        return true;
    }

    private void ClearRefusal(Guid instanceId)
    {
        if (refusedInstances.TryRemove(instanceId, out _))
            faultedPlugins.TryRemove(instanceId, out _);
    }

    private async Task RetireRefusedAsync(Guid instanceId)
    {
        ClearRefusal(instanceId);
        secretWaits.Clear(instanceId);
        await WorkloadIngestion.RetireAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
        if (runtimeRecords.Get(instanceId) is { Status: not InstanceStatus.Stopped } record)
            runtimeRecords.SetFinal(instanceId, record.PluginTypeId, record.Version, InstanceStatus.Stopped);
        runtimeRecords.NoteStopCompleted(instanceId);
    }
}
