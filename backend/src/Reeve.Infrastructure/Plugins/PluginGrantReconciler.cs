using Microsoft.Extensions.Logging;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginGrantReconciler(
    IAlertSubscriberGrants alertSubscribers,
    ILogger<PluginGrantReconciler> logger)
{
    internal readonly record struct GrantPassResult(int Rebuilt, bool Unsettled);

    private readonly SemaphoreSlim passLock = new(1, 1);

    internal async Task<GrantPassResult> PassAsync(IPluginGrantStore store, CancellationToken cancellationToken)
    {
        await passLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReconcileAlertSubscribersAsync(store, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            passLock.Release();
        }
    }

    private async Task<GrantPassResult> ReconcileAlertSubscribersAsync(IPluginGrantStore store, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<(Guid RepositoryId, string TypeKey), StoredGrant?>();
        var rebuilt = 0;
        var unsettled = false;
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
                    rebuilt++;
                    LogAlertSubscriberRebuilt(logger, alertSubscriber.SubscriberType, alertSubscriber.Grant.PluginTypeId);
                    break;
                case AlertSubscriberRebuild.AlreadyMoved:
                    break;
                default:
                    unsettled = true;
                    LogAlertSubscriberWithdrawn(logger, alertSubscriber.SubscriberType, alertSubscriber.Grant.PluginTypeId);
                    break;
            }
        }

        return new GrantPassResult(rebuilt, unsettled);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Rebuilt plugin alert subscriber '{SubscriberType}' of '{PluginTypeId}' on its current permission grant.")]
    private static partial void LogAlertSubscriberRebuilt(ILogger logger, string subscriberType, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin alert subscriber '{SubscriberType}' of '{PluginTypeId}' was withdrawn after a failed rebuild; it receives no alerts until a later pass rebuilds it.")]
    private static partial void LogAlertSubscriberWithdrawn(ILogger logger, string subscriberType, string pluginTypeId);
}
