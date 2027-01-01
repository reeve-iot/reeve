using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepConsents(
    IServiceScopeFactory scopes,
    IConfigView<UpkeepState> upkeep,
    IConfigView<OpenAlertState> openAlerts,
    TimeProvider time,
    ILogger<PluginUpkeepConsents> logger)
{
    internal static readonly TimeSpan UnobservedRolloutLimit = TimeSpan.FromHours(1);

    private readonly HashSet<PluginUpdateEnded> enforced = [];

    public async Task RetryHeldAsync(CancellationToken cancellationToken)
    {
        if (openAlerts.TryGet()?.Open([WorkloadConsentEnforcer.DiagnosticKind]).Any(WorkloadConsentEnforcer.IsConsentUnchecked) != true)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().RetryHeldAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnforceAfterEndedUpdatesAsync(CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow() - UnobservedRolloutLimit;
        enforced.RemoveWhere(update => update.EndedAtUtc <= since);
        var fresh = (upkeep.TryGet()?.EndedUpdates ?? [])
            .Where(update => update.EndedAtUtc > since && !enforced.Contains(update))
            .ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var instanceIds = fresh.Select(update => update.PluginInstanceId).Distinct().ToList();
        var db = services.GetRequiredService<ReeveDbContext>();
        var typeOfInstance = await db.PluginInstances.AsNoTracking()
            .Where(instance => instanceIds.Contains(instance.Id))
            .ToDictionaryAsync(instance => instance.Id, instance => instance.PluginTypeId, cancellationToken).ConfigureAwait(false);
        var applications = await db.WorkloadApplications.AsNoTracking()
            .Where(application => instanceIds.Contains(application.Id))
            .ToDictionaryAsync(application => application.Id, application => application.DisplayName, cancellationToken).ConfigureAwait(false);
        var enforcer = services.GetRequiredService<IWorkloadConsentEnforcer>();
        var applicationEnforcer = services.GetRequiredService<IApplicationConsentEnforcer>();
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

                enforced.UnionWith(updates);
                continue;
            }

            foreach (var ofOneId in updates.GroupBy(update => update.PluginInstanceId))
            {
                if (applications.TryGetValue(ofOneId.Key, out var displayName)
                    && !await applicationEnforcer.TryEnforceAsync(ofOneId.Key, displayName, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                enforced.UnionWith(ofOneId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workload consent of '{PluginTypeId}' could not be enforced after its update ended; the next pass tries again.")]
    private static partial void LogNotEnforced(ILogger logger, string pluginTypeId, Exception exception);
}
