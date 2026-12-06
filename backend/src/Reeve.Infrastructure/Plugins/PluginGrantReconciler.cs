using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginGrantReconciler(
    IRunningPluginGrants instances,
    IArmedTriggerGrants armedTriggers,
    IAlertSubscriberGrants alertSubscribers,
    ILogger<PluginGrantReconciler> logger)
{
    internal readonly record struct GrantPassResult(int Reloaded, bool Unsettled);

    private readonly SemaphoreSlim passLock = new(1, 1);
    private readonly HashSet<string> unresolvedProvisionalTypes = new(StringComparer.OrdinalIgnoreCase);

    internal void ResetRecoveryBackoffs() => instances.ResetRecoveryBackoffs();

    internal async Task<GrantPassResult> PassAsync(IPluginGrantStore store, CancellationToken cancellationToken)
    {
        await passLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rows = new Dictionary<(Guid RepositoryId, string TypeKey), StoredGrant?>();
            var provisionalResolutions = new Dictionary<string, (Guid RepositoryId, PluginManifestPermissions Requested)?>(StringComparer.OrdinalIgnoreCase);
            var reloaded = 0;
            var unsettled = false;

            foreach (var armed in armedTriggers.ArmedGrants())
            {
                var grant = armed.Grant;
                var resolvedProvisional = false;
                if (grant.IsProvisional)
                {
                    if (!provisionalResolutions.TryGetValue(grant.PluginTypeId, out var resolution))
                    {
                        try
                        {
                            resolution = await grant.ResolveProvisionalAsync!(cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (unresolvedProvisionalTypes.Add(grant.PluginTypeId))
                                logger.LogWarning(ex, "Could not resolve provisional WASM trigger grant for '{PluginTypeId}'; its plugin_grant generation's next pass retries.", grant.PluginTypeId);
                            unsettled = true;
                            resolution = null;
                        }
                        provisionalResolutions.Add(grant.PluginTypeId, resolution);
                    }
                    if (resolution is { } resolved)
                    {
                        unresolvedProvisionalTypes.Remove(grant.PluginTypeId);
                        resolvedProvisional = true;
                        grant = grant with { RepositoryId = resolved.RepositoryId, Requested = resolved.Requested };
                    }
                }

                if (!resolvedProvisional)
                {
                    var row = await CurrentGrantAsync(grant, rows, store, cancellationToken).ConfigureAwait(false);
                    var current = PluginEffectiveGrant.Resolve(grant.RepositoryId, grant.Requested, row);
                    if (grant.Effective.Matches(current))
                    {
                        continue;
                    }
                }

                armedTriggers.RequestRearm(armed);
                reloaded++;
                unsettled = true;
                LogReArmingWASMTriggerCurrent(logger, armed.TriggerId, armed.Grant.PluginTypeId);
            }

            foreach (var alertSubscriber in alertSubscribers.SubscriberGrants())
            {
                var row = await CurrentGrantAsync(alertSubscriber.Grant, rows, store, cancellationToken).ConfigureAwait(false);
                var current = PluginEffectiveGrant.Resolve(
                    alertSubscriber.Grant.RepositoryId, alertSubscriber.Grant.Requested, row);
                if (!alertSubscriber.Withdrawn && alertSubscriber.Grant.Effective.Matches(current))
                {
                    continue;
                }

                var outcome = await alertSubscribers.RebuildForGrantAsync(alertSubscriber, cancellationToken)
                    .ConfigureAwait(false);
                switch (outcome)
                {
                    case AlertSubscriberRebuild.Rebuilt:
                        reloaded++;
                        LogRebuiltPluginAlertSubscriberCurrent(logger, alertSubscriber.SubscriberType, alertSubscriber.Grant.PluginTypeId);
                        break;
                    case AlertSubscriberRebuild.AlreadyMoved:
                        break;
                    default:
                        unsettled = true;
                        LogPluginAlertSubscriberWithdrawnAfter(logger, alertSubscriber.SubscriberType, alertSubscriber.Grant.PluginTypeId);
                        break;
                }
            }

            foreach (var running in instances.RunningGrants())
            {
                var grant = running.Grant;
                var resolvedProvisional = false;
                if (grant.IsProvisional)
                {
                    if (!provisionalResolutions.TryGetValue(grant.PluginTypeId, out var resolution))
                    {
                        try
                        {
                            resolution = await grant.ResolveProvisionalAsync!(cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (unresolvedProvisionalTypes.Add(grant.PluginTypeId))
                                logger.LogWarning(ex, "Could not resolve provisional instance grant for '{PluginTypeId}'; its plugin_grant generation's next pass retries.", grant.PluginTypeId);
                            unsettled = true;
                            resolution = null;
                        }
                        provisionalResolutions.Add(grant.PluginTypeId, resolution);
                    }
                    if (resolution is { } resolved)
                    {
                        unresolvedProvisionalTypes.Remove(grant.PluginTypeId);
                        resolvedProvisional = true;
                        grant = grant with { RepositoryId = resolved.RepositoryId, Requested = resolved.Requested };
                    }
                }

                var row = await CurrentGrantAsync(grant, rows, store, cancellationToken).ConfigureAwait(false);
                var current = PluginEffectiveGrant.Resolve(grant.RepositoryId, grant.Requested, row);
                if (!resolvedProvisional && running.Grant.Effective.Matches(current))
                {
                    continue;
                }

                unsettled = true;
                if (instances.TryRequestReloadForGrant(running.InstanceId, current, out var completion))
                {
                    reloaded++;
                    _ = ObserveReloadAsync(running, completion);
                }
            }

            return new GrantPassResult(reloaded, unsettled);
        }
        finally
        {
            passLock.Release();
        }
    }

    private async Task ObserveReloadAsync(RunningPluginGrant running, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok ok:
                    LogReloadedPluginInstanceOntoCurrent(logger, running.InstanceId, running.Grant.PluginTypeId, ok.Version);
                    break;
                case CallResult.NotApplicable:
                case CallResult.Gone:
                case CallResult.NotStarted:
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                    LogReloadPluginInstancePermissionChange(logger, running.InstanceId, running.Grant.PluginTypeId);
                    break;
                default:
                    WarnAboutFailedReload(running, answer.Result);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reload of plugin instance {InstanceId} of '{PluginTypeId}' for a permission change failed.",
                running.InstanceId, running.Grant.PluginTypeId);
        }
    }

    private static async Task<StoredGrant?> CurrentGrantAsync(
        PluginGrantSnapshot grant,
        Dictionary<(Guid RepositoryId, string TypeKey), StoredGrant?> rows,
        IPluginGrantStore store,
        CancellationToken cancellationToken)
    {
        var key = (grant.RepositoryId, grant.PluginTypeId.Trim().ToLowerInvariant());
        if (rows.TryGetValue(key, out var row))
        {
            return row;
        }

        row = await store.LoadAsync(key.RepositoryId, grant.PluginTypeId, cancellationToken).ConfigureAwait(false);
        rows[key] = row;
        return row;
    }

    private void WarnAboutFailedReload(RunningPluginGrant running, CallResult result)
    {
        if (instances.RunningGrants().Any(grant => grant.InstanceId == running.InstanceId))
        {
            logger.LogWarning(
                "Could not reload plugin instance {InstanceId} of '{PluginTypeId}' after a permission change ({Result}); "
                + "it is still running on the grant it was wired with, and the generation's next pass reloads it.",
                running.InstanceId, running.Grant.PluginTypeId, result);
        }
        else
        {
            logger.LogWarning(
                "Reloading plugin instance {InstanceId} of '{PluginTypeId}' after a permission change failed once it was "
                + "stopped ({Result}); recovery restarts it on the new grant.",
                running.InstanceId, running.Grant.PluginTypeId, result);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-arming WASM trigger {TriggerId} of '{PluginTypeId}' on its current permission grant.")]
    private static partial void LogReArmingWASMTriggerCurrent(ILogger logger, Guid triggerId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rebuilt plugin alert subscriber '{SubscriberType}' of '{PluginTypeId}' on its current permission grant.")]
    private static partial void LogRebuiltPluginAlertSubscriberCurrent(ILogger logger, string subscriberType, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin alert subscriber '{SubscriberType}' of '{PluginTypeId}' was withdrawn after a failed rebuild; it receives no alerts until a later pass rebuilds it.")]
    private static partial void LogPluginAlertSubscriberWithdrawnAfter(ILogger logger, string subscriberType, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reloaded plugin instance {InstanceId} of '{PluginTypeId}' onto its current permission grant ({Version}).")]
    private static partial void LogReloadedPluginInstanceOntoCurrent(ILogger logger, Guid instanceId, string pluginTypeId, string? version);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reload of plugin instance {InstanceId} of '{PluginTypeId}' for a permission change was cancelled.")]
    private static partial void LogReloadPluginInstancePermissionChange(ILogger logger, Guid instanceId, string pluginTypeId);
}
