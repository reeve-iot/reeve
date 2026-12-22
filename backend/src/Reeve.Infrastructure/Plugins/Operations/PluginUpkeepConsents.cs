using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepConsents(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<PluginUpkeepConsents> logger)
{
    private readonly HashSet<PluginUpdateEnded> enforced = [];

    public async Task RetryHeldAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().RetryHeldAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnforceAfterEndedUpdatesAsync(CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow() - StagedUpdateGrant.UnobservedRolloutLimit;
        enforced.RemoveWhere(update => update.EndedAtUtc <= since);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var fresh = (await services.GetRequiredService<IActivePluginUpdates>().EndedSinceAsync(since, cancellationToken).ConfigureAwait(false))
            .Where(update => !enforced.Contains(update))
            .ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        var instanceIds = fresh.Select(update => update.PluginInstanceId).Distinct().ToList();
        var typeOfInstance = await services.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
            .Where(instance => instanceIds.Contains(instance.Id))
            .ToDictionaryAsync(instance => instance.Id, instance => instance.PluginTypeId, cancellationToken).ConfigureAwait(false);
        var enforcer = services.GetRequiredService<IWorkloadConsentEnforcer>();
        foreach (var updates in fresh.GroupBy(
                     update => typeOfInstance.GetValueOrDefault(update.PluginInstanceId), StringComparer.OrdinalIgnoreCase))
        {
            if (updates.Key is { } pluginTypeId)
            {
                try
                {
                    await enforcer.EnforceModuleAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    LogNotEnforced(logger, pluginTypeId, exception);
                    continue;
                }
            }

            enforced.UnionWith(updates);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workload consent of '{PluginTypeId}' could not be enforced after its update ended; the next pass tries again.")]
    private static partial void LogNotEnforced(ILogger logger, string pluginTypeId, Exception exception);
}
