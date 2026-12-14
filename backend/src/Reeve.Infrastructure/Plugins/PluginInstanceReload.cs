using System.Runtime.ExceptionServices;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions.Reload;

namespace Reeve.Infrastructure.Plugins;

using RunningEntry = (Reeve.PluginAbstractions.IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, string AssemblyPath, Reeve.PluginAbstractions.IPluginFactory Factory, Reeve.PluginAbstractions.IPluginHostServices HostServices, long Incarnation);

internal sealed class PluginInstanceReload(
    PluginInstanceManager owner, Guid instanceId, string pluginTypeId,
    PluginInstanceManager.InstanceLane lane, PluginInstanceManager.LaneOperation op)
{
    private readonly CancellationToken cancellationToken = op.StartToken;
    private readonly bool forMove = op.Kind == PluginInstanceManager.LaneRequestKind.ReloadForPool;

    internal async Task<PluginInstanceManager.CallExit> RunAsync()
    {
        await using var guarded = await owner.ReloadGuard
            .BeginAsync(instanceId, op.StopToken).ConfigureAwait(false);

        PluginInstanceManager.LogStartingReloadPluginInstance(owner.Logger, instanceId);

        var oldVersion = owner.RunningVersionOf(instanceId);
        var target = owner.ResolveAssemblyPathAndPin(pluginTypeId);
        if (target is PluginAssemblyPathSelection.Refused refused)
        {
            var (code, reason) = PluginInstanceManager.DescribeEntryRefusal(refused.Reason);
            await owner.AuditEntryRefusalAsync(instanceId, pluginTypeId, code, refused.Reason.RequiredRuntimeMajor, cancellationToken);
            return RefuseReload(refused.Pin, reason, code, refused.Reason.UpgradeHostCures, repeatsOnBoot: true);
        }
        var targetEntry = target as PluginAssemblyPathSelection.Resolved;
        var pinReadFailed = targetEntry?.PinReadFailed
            ?? ((PluginAssemblyPathSelection.Missing)target).PinReadFailed;
        if (pinReadFailed)
        {
            owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null,
                "the installed version could not be read; the newest version on disk was used");
        }

        if (await JudgeTargetAsync(targetEntry) is { } refusedTarget)
            return refusedTarget;

        return await SwapAsync(oldVersion).ConfigureAwait(false);
    }

    private async Task<PluginInstanceManager.CallExit> SwapAsync(string? oldVersion)
    {
        var swap = await StopForReloadAsync(oldVersion).ConfigureAwait(false);
        if (swap.Exit is { } failedExit)
            return failedExit;

        var drainedState = swap.DrainedState;
        var started = await owner.StartInstanceInternalAsync(instanceId, lane, op);
        if (started.Result is not CallResult.Ok ok)
            return started;

        if (drainedState is not null
            && owner.RunningPlugins.TryGetValue(instanceId, out var freshEntry)
            && PluginCapabilities.Of<IPluginDrainable>(freshEntry.Plugin) is { } drainableFresh)
        {
            await new PluginInstanceDrain(owner, instanceId, pluginTypeId)
                .RestoreAsync(drainableFresh, drainedState, ok.Version, cancellationToken);
        }

        PluginInstanceManager.LogPluginInstanceReloadedSuccessfully(owner.Logger, instanceId);
        return new PluginInstanceManager.CallExit(ok, null);
    }

    private PluginInstanceManager.CallExit RefuseReload(
        string? version, string reason, string occurrenceReason, bool hostUpgradeCures, bool repeatsOnBoot, bool carriesVersion = false)
    {
        if (forMove)
            owner.RuntimeRecords.RecordOccurrenceUnlessRepeated(pluginTypeId, new FaultSubject.Instance(instanceId), version, occurrenceReason);
        else
            owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), version, occurrenceReason);
        if (hostUpgradeCures)
            owner.MarkHostUpgradeRequired(instanceId, reason);
        var refusal = CallResult.Failed.Refusal(reason, version, repeatsOnBoot, hostUpgradeCures);
        return new PluginInstanceManager.CallExit(
            carriesVersion ? refusal with { Version = version } : refusal,
            ExceptionDispatchInfo.Capture(new InvalidOperationException(reason)));
    }

    private async Task<PluginInstanceManager.CallExit?> JudgeTargetAsync(PluginAssemblyPathSelection.Resolved? targetEntry)
    {
        var assemblyPath = targetEntry?.Path ?? "";
        var judgeAt = targetEntry?.Pin;
        var compatibilityWarning = PluginInstanceManager.UnmetFloorWarning(targetEntry);

        if (string.IsNullOrEmpty(assemblyPath))
            return null;

        switch (owner.SelectNativeType(instanceId, pluginTypeId, assemblyPath))
        {
            case PooledTypeSelection.Refused typeRefusal:
                return RefuseReload(
                    judgeAt, typeRefusal.Problem, typeRefusal.Occurrence, hostUpgradeCures: typeRefusal.UpgradeHostCures,
                    repeatsOnBoot: typeRefusal.RepeatsOnBoot);
            case PooledTypeSelection.Selected { Factory: PooledPluginFactory pooled }:
                return await JudgePooledTargetAsync(pooled, judgeAt, compatibilityWarning).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<PluginInstanceManager.CallExit?> JudgePooledTargetAsync(
        PooledPluginFactory pooled, string? judgeAt, string? compatibilityWarning)
    {
        if (owner.PoolHostRule.HoldsFor(pooled.PluginTypeId) || pooled.AssignedPool is not { } assignedPool)
            return null;

        try
        {
            if (await pooled.WouldRefuseForMissingProxyAddressAsync(assignedPool, cancellationToken).ConfigureAwait(false))
            {
                var missing = PooledCallFailures.ProxyAddressMissing(pluginTypeId, assignedPool).Message;
                return RefuseReload(
                    judgeAt, missing, missing, hostUpgradeCures: false,
                    repeatsOnBoot: false, carriesVersion: true);
            }
        }
        catch (Exception ex) when (!owner.IsCallerCancellation(ex, cancellationToken))
        {
            PluginInstanceManager.LogReloadEgressAddressUnchecked(owner.Logger, ex, instanceId, pluginTypeId);
        }

        try
        {
            await pooled.VerifyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException verdict) when (verdict.IsVerificationVerdict)
        {
            var refusal = PluginInstanceManager.StartRefusalOf(verdict, compatibilityWarning);
            return RefuseReload(
                judgeAt, refusal.Failure, refusal.Occurrence!, refusal.HostUpgradeCures, repeatsOnBoot: true);
        }
        catch (PooledPluginCallException noPool)
            when (forMove && PooledCallFailures.MetNoPoolOrLostIt(noPool))
        {
            return RefuseReload(
                judgeAt, noPool.Message, noPool.Message, hostUpgradeCures: false,
                repeatsOnBoot: false);
        }
        catch (Exception ex) when (!owner.IsCallerCancellation(ex, cancellationToken))
        {
            PluginInstanceManager.LogReloadTargetUnverified(owner.Logger, ex, instanceId, pluginTypeId);
        }

        return null;
    }

    private async Task<ReloadSwap> StopForReloadAsync(string? oldVersion)
    {
        var stopToken = op.StopToken;
        byte[]? drainedState = null;
        if (owner.RunningPlugins.TryGetValue(instanceId, out var running) && PluginCapabilities.Of<IPluginDrainable>(running.Plugin) is { } drainableRunning)
        {
            drainedState = await new PluginInstanceDrain(owner, instanceId, pluginTypeId)
                .CaptureAsync(oldVersion, drainableRunning, stopToken);
        }

        RunningEntry? detached;
        lock (lane.Gate)
        {
            if (!op.MayPublish)
                return new ReloadSwap(PluginInstanceManager.CallExit.Abandon(), null);
            detached = owner.Detach(instanceId);
            op.Detached = detached;
        }
        var stopped = await owner.StopCoreAsync(instanceId, op.TakeDetached(), stopToken);
        if (stopped.Failure is not null)
        {
            var failedStop = stopped.Result is CallResult.FailedToStop f ? new CallResult.Failed(f.Reason, null) : stopped.Result;
            return new ReloadSwap(new PluginInstanceManager.CallExit(failedStop, stopped.Failure), null);
        }

        if (stopped.Result is CallResult.Cancelled or CallResult.Refused)
        {
            return new ReloadSwap(PluginInstanceManager.CallExit.Abandon(), null);
        }

        return new ReloadSwap(null, drainedState);
    }

    private readonly record struct ReloadSwap(PluginInstanceManager.CallExit? Exit, byte[]? DrainedState);
}
