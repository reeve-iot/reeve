using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct NativeHotLoadResult(Runtime.ActivationRemedy Remedy, string? Reason = null, bool ReloadFailed = false);

internal sealed record NativeActivationTail(
    Runtime.ActivationCall? Registration,
    Runtime.BlockSwapOutcome? Blocks = null,
    Runtime.AlertSubscriberSwapOutcome? AlertSubscribers = null)
{
    public static async Task<NativeActivationTail> AfterAsync(
        NativeRegisterOutcome prepared, IReadOnlyList<Runtime.ActivationCall> loads,
        CancellationToken cancellationToken)
    {
        var completed = await prepared.AfterInstanceCallsAsync(
            [prepared.Call, .. loads], RegistryCommits.Immediate, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(
            completed.Call,
            completed.BlocksOutcome,
            completed.AlertSubscribersOutcome);
    }

    public string? PartsAfterRestart =>
        AlertSubscribers is { Result: Runtime.PartSwapResult.AfterRestart } ? string.Join("; ", PartsLeftBehind()) : null;

    public IEnumerable<string> PartsLeftBehind()
    {
        if (Blocks is { Swapped: false } blocks)
            yield return blocks.Describe();
        if (AlertSubscribers is { Swapped: false } alertSubscribers)
            yield return alertSubscribers.Describe();
    }
}

internal static partial class PluginHotActivation
{
    internal static NativeHotLoadResult JudgeWasmInstall(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        string targetVersion,
        WasmHotActivation? activation,
        string? hostFailure,
        bool stopping,
        ILogger logger)
    {
        var outcome = activation?.Outcome
            ?? Runtime.ActivationOutcome.Ran(
                targetVersion, [], hostFailure ?? "the hot installer returned no outcome", stopping);
        var (remedy, reason, _) = Runtime.ActivationRemedyFunction.Classify(outcome, partsAfterRestart: null);
        if (remedy != Runtime.ActivationRemedy.None)
        {
            logger.LogWarning(
                "Plugin install: WASM plugin at {Version} is not active on this replica ({Reason}); the remedy is {Remedy}.",
                targetVersion, LogValue.Safe(reason), remedy);
        }
        else if (outcome.Verdict == Runtime.ActivationVerdict.Failed && logger.IsEnabled(LogLevel.Information))
        {
            var loggedReason = LogValue.Safe(outcome.Reason);
            LogWasmInstanceFailedAfterRegistration(logger, targetVersion, loggedReason);
        }

        if (instanceId is { } badged)
        {
            var badgeReason = remedy == Runtime.ActivationRemedy.Restart
                && activation?.Registration is { Registered: false, DeclineReason: { } decline }
                    ? decline
                    : reason;
            MarkRemedy(pluginInstanceManager, badged, remedy, badgeReason);
        }

        return new NativeHotLoadResult(remedy, reason);
    }

    internal static void MarkRemedy(
        IPluginInstanceManager pluginInstanceManager, Guid instanceId, Runtime.ActivationRemedy remedy, string? reason)
    {
        switch (remedy)
        {
            case Runtime.ActivationRemedy.Restart:
                pluginInstanceManager.MarkRequiresRestart(instanceId, reason);
                break;
            case Runtime.ActivationRemedy.UpgradeHost:
                pluginInstanceManager.MarkHostUpgradeRequired(instanceId, reason);
                break;
            case Runtime.ActivationRemedy.ReplaceArtifact:
                pluginInstanceManager.MarkArtifactRejected(instanceId, reason);
                break;
            default:
                pluginInstanceManager.ClearRemedy(instanceId);
                break;
        }
    }

    internal static (bool RequiresRestart, string? HostUpgradeReason, string? ArtifactRejectedReason) ResponseFields(
        NativeHotLoadResult hotLoad) => hotLoad.Remedy switch
        {
            Runtime.ActivationRemedy.Restart => (true, null, null),
            Runtime.ActivationRemedy.UpgradeHost => (false, hotLoad.Reason, null),
            Runtime.ActivationRemedy.ReplaceArtifact => (false, null, hotLoad.Reason),
            _ => (false, null, null),
        };

    internal static async Task<NativeHotLoadResult> HotLoadNativeInstanceAsync(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        bool isEnabled,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        CancellationToken cancellationToken,
        bool inSafeMode = false,
        bool stopping = false)
    {
        var load = await LoadNativeInstanceAsync(
            pluginInstanceManager, instanceId, isEnabled, targetVersion, registration, logger, inSafeMode, cancellationToken);
        return ClassifyNativeInstance(
            pluginInstanceManager, instanceId, targetVersion, load,
            new NativeActivationTail(registration), logger, stopping);
    }

    private static async Task<Runtime.ActivationCall?> LoadNativeInstanceAsync(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        bool isEnabled,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        bool inSafeMode,
        CancellationToken cancellationToken)
    {
        if (!isEnabled || instanceId is not { } id)
            return null;

        var running = pluginInstanceManager.IsInstanceRunning(id);
        var subject = new Runtime.FaultSubject.Instance(id);
        if (inSafeMode)
            return new Runtime.ActivationCall(
                running ? Runtime.CallKind.Reload : Runtime.CallKind.Start, subject, new Runtime.CallResult.SkippedSafeMode());
        if (running)
            return new Runtime.ActivationCall(
                Runtime.CallKind.Reload, subject, await pluginInstanceManager.ReloadPluginInstanceWithResultAsync(id, cancellationToken));
        return (await Runtime.ActivationStart.StartAtTargetAsync(
            pluginInstanceManager, id, RegisteredTypeOf(registration), targetVersion, Runtime.ActivationStart.TargetOwnedByCaller, logger, cancellationToken)).Call;
    }

    private static NativeHotLoadResult ClassifyNativeInstance(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        string targetVersion,
        Runtime.ActivationCall? load,
        NativeActivationTail tail,
        ILogger logger,
        bool stopping)
    {
        var reloadFailed = load is
        {
            Kind: Runtime.CallKind.Reload,
            Result: not (Runtime.CallResult.Ok or Runtime.CallResult.SkippedSafeMode or Runtime.CallResult.NotStarted),
        };

        Runtime.ActivationCall[] calls = [.. new[] { tail.Registration, load }.OfType<Runtime.ActivationCall>()];
        var outcome = Runtime.ActivationOutcome.Ran(targetVersion, calls, hostFailure: null, stopping);
        var classification = Runtime.ActivationRemedyFunction.Classify(outcome, tail.PartsAfterRestart);
        var (remedy, reason, _) = classification;

        LogNativeInstanceRemedy(logger, instanceId?.ToString() ?? "(no instance)", targetVersion, load, outcome, classification);

        if (instanceId is { } badged)
            MarkRemedy(pluginInstanceManager, badged, remedy, NativeBadgeReason(targetVersion, load, outcome, remedy, reason));

        return new NativeHotLoadResult(remedy, reason, reloadFailed);
    }

    private static void LogNativeInstanceRemedy(
        ILogger logger, string loggedInstance, string targetVersion, Runtime.ActivationCall? load,
        Runtime.ActivationOutcome outcome, Runtime.ActivationClassification classification)
    {
        var (remedy, reason, refusedCall) = classification;
        if (remedy == Runtime.ActivationRemedy.UpgradeHost)
        {
            logger.LogError(
                "Plugin install: native instance {InstanceId} was updated but cannot load on this backend — {Reason} A restart will not change this.",
                loggedInstance, LogValue.Safe(reason));
        }
        else if (refusedCall is { } refused)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} had its {Step} refused ({Reason}); the replica repeats the refusal until the artifact changes or the backend restarts.",
                loggedInstance, refused.Kind.ToString().ToLowerInvariant(), LogValue.Safe(reason));
        }
        else if (remedy == Runtime.ActivationRemedy.None && outcome.Verdict == Runtime.ActivationVerdict.Failed)
        {
            LogNativeInstanceFailure(logger, loggedInstance, targetVersion, load, outcome);
        }
        else if (remedy == Runtime.ActivationRemedy.Restart && outcome.Verdict == Runtime.ActivationVerdict.Succeeded)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} is registered at {Version} but needs a restart: {Reason}",
                loggedInstance, targetVersion, LogValue.Safe(reason));
        }
        else if (remedy == Runtime.ActivationRemedy.Restart)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} is not running version {Version} ({Reason}); a restart is required.",
                loggedInstance, targetVersion, LogValue.Safe(reason));
        }
    }

    private static void LogNativeInstanceFailure(
        ILogger logger, string loggedInstance, string targetVersion, Runtime.ActivationCall? load, Runtime.ActivationOutcome outcome)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;

        var loggedReason = LogValue.Safe(outcome.Reason);
        if (load is { Kind: Runtime.CallKind.Reload, Result: Runtime.CallResult.Failed { IsRefusal: true } })
            LogNativeInstanceReloadRefusedBeforeStop(logger, targetVersion, loggedInstance, loggedReason);
        else if (load is { Result: Runtime.CallResult.Failed { AwayPoolId: { } awayPool } })
            LogNativeInstanceDidNotStartInOutsidePool(logger, targetVersion, loggedInstance, awayPool, loggedReason);
        else if (load is { Result: Runtime.CallResult.Failed { UnsettledPoolId: { } unsettledPool } })
            LogNativeInstanceDidNotStartInOutsidePool(logger, targetVersion, loggedInstance, unsettledPool, loggedReason);
        else
            LogNativeInstanceFailedAfterRegistration(logger, targetVersion, loggedInstance, loggedReason);
    }

    private static string? NativeBadgeReason(
        string targetVersion, Runtime.ActivationCall? load, Runtime.ActivationOutcome outcome,
        Runtime.ActivationRemedy remedy, string? reason)
    {
        var loadFellShort = load?.Result switch
        {
            null or Runtime.CallResult.SkippedSafeMode or Runtime.CallResult.NotApplicable
                or Runtime.CallResult.NotStarted => false,
            Runtime.CallResult.Ok ok => ok.Version != targetVersion,
            _ => true,
        };
        return remedy switch
        {
            Runtime.ActivationRemedy.Restart when outcome.Verdict == Runtime.ActivationVerdict.Succeeded => reason,
            Runtime.ActivationRemedy.Restart when loadFellShort =>
                "Native plugin updated but could not be loaded without a service restart.",
            Runtime.ActivationRemedy.Restart =>
                "Native plugin updated, but its type could not be registered without a service restart.",
            _ => reason,
        };
    }

    private static string RegisteredTypeOf(Runtime.ActivationCall? registration) =>
        registration?.Subject is Runtime.FaultSubject.Registration { PluginTypeId: var pluginTypeId } ? pluginTypeId : "(unregistered type)";

    internal static async Task<NativeHotLoadResult> HotLoadNativeInstancesAsync(
        IPluginInstanceManager pluginInstanceManager,
        IEnumerable<Guid> typeInstanceIds,
        IEnumerable<Guid> enabledInstanceIds,
        string pluginTypeId,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        CancellationToken cancellationToken,
        bool inSafeMode = false,
        bool stopping = false,
        Func<IReadOnlyList<Runtime.ActivationCall>, Task<NativeActivationTail>>? afterLoads = null)
    {
        var running = pluginInstanceManager.GetRunningInstanceIds(pluginTypeId).ToHashSet();
        var enabled = enabledInstanceIds.ToHashSet();
        var instances = typeInstanceIds.Concat(running).Distinct().ToArray();

        var loads = new List<(Guid Id, Runtime.ActivationCall? Load)>(instances.Length);
        foreach (var id in instances)
        {
            loads.Add((id, await LoadNativeInstanceAsync(
                pluginInstanceManager, id, enabled.Contains(id) || running.Contains(id), targetVersion, registration,
                logger, inSafeMode, cancellationToken)));
        }

        var tail = afterLoads is null
            ? new NativeActivationTail(registration)
            : await afterLoads([.. loads.Select(load => load.Load).OfType<Runtime.ActivationCall>()]);
        if (instances.Length == 0)
            return ClassifyNativeInstance(pluginInstanceManager, null, targetVersion, null, tail, logger, stopping);

        var results = loads
            .Select(load => ClassifyNativeInstance(pluginInstanceManager, load.Id, targetVersion, load.Load, tail, logger, stopping))
            .ToList();

        var worst = results.OrderByDescending(result => RemedyRank(result.Remedy)).First();
        return worst with { ReloadFailed = results.Any(result => result.ReloadFailed) };
    }

    private static int RemedyRank(Runtime.ActivationRemedy remedy) => remedy switch
    {
        Runtime.ActivationRemedy.UpgradeHost => 3,
        Runtime.ActivationRemedy.ReplaceArtifact => 2,
        Runtime.ActivationRemedy.Restart => 1,
        _ => 0,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: WASM plugin at {Version} is registered; an instance failed to start in that version's own code ({Reason}). Its health shows the fault, and the replica retries the start.")]
    private static partial void LogWasmInstanceFailedAfterRegistration(ILogger logger, string version, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: native plugin at {Version} is registered; instance {InstanceId} failed in that version's own code ({Reason}). Its health shows the fault, and the replica retries the start.")]
    private static partial void LogNativeInstanceFailedAfterRegistration(ILogger logger, string version, string instanceId, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: native plugin at {Version} is registered; instance {InstanceId} did not start in the pool '{PoolId}', which connects from outside ({Reason}); its health shows the fault, and the replica retries the start.")]
    private static partial void LogNativeInstanceDidNotStartInOutsidePool(ILogger logger, string version, string instanceId, string poolId, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: native plugin at {Version} is registered; instance {InstanceId} kept running the previous version because its reload was refused ({Reason}); the refusal is recorded at that version.")]
    private static partial void LogNativeInstanceReloadRefusedBeforeStop(ILogger logger, string version, string instanceId, string? reason);
}
