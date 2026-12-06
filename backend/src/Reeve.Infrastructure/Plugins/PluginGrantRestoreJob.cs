using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginGrantRestoreJob(
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILogger<PluginGrantRestoreJob> logger) : IOwnedJob
{
    public const string Key = "plugin-grant-restore";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    internal Func<ReeveDbContext, Guid, CancellationToken, Task<Reeve.Domain.Entities.PluginGrant?>> LockGrantAsync { get; init; }
        = LockGrantForUpdateAsync;

    private static Task<Reeve.Domain.Entities.PluginGrant?> LockGrantForUpdateAsync(
        ReeveDbContext db, Guid grantId, CancellationToken cancellationToken)
        => db.PluginGrants
            .FromSql($"SELECT * FROM integration.plugin_grants WHERE \"Id\" = {grantId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    private readonly HashSet<PluginUpdateEnded> enforcedEnded = [];

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        enforcedEnded.Clear();
        using var timer = new PeriodicTimer(Interval);
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(context, stop).ConfigureAwait(false); }
            catch (OwnershipLostException) { return; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning(exception, "Settling staged plugin update grants failed; the next pass retries."); }
            try { await timer.WaitForNextTickAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }

    internal async Task RunOnceAsync(OwnedContext owner, CancellationToken cancellationToken)
    {
        List<Guid> grantIds;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            grantIds = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginGrants.AsNoTracking()
                .Where(grant => grant.UpdateRestorePointJson != null)
                .Select(grant => grant.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var grantId in grantIds)
        {
            try
            {
                await SettleAsync(owner, grantId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Plugin grant {GrantId}: its staged update could not be settled; the next pass retries.", grantId);
            }
        }

        await EnforceAfterEndedUpdatesAsync(cancellationToken).ConfigureAwait(false);
        await RetryHeldConsentAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RetryHeldConsentAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().RetryHeldAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Retrying the workload consent of held plugin instances failed; the next pass retries.");
        }
    }

    private async Task EnforceAfterEndedUpdatesAsync(CancellationToken cancellationToken)
    {
        var since = clock.UtcNow - StagedUpdateGrant.UnobservedRolloutLimit;
        enforcedEnded.RemoveWhere(update => update.EndedAtUtc <= since);
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var fresh = (await services.GetRequiredService<IActivePluginUpdates>().EndedSinceAsync(since, cancellationToken).ConfigureAwait(false))
            .Where(update => !enforcedEnded.Contains(update))
            .ToList();
        if (fresh.Count == 0) return;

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
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Enforcing workload consent for '{PluginTypeId}' after its update ended failed; the next pass retries.", pluginTypeId);
                    continue;
                }
            }

            enforcedEnded.UnionWith(updates);
        }
    }

    internal async Task<StagedUpdateGrantSettled> SettleAsync(OwnedContext owner, Guid grantId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ReeveDbContext>();

        Reeve.Domain.Entities.PluginGrant? grant;
        StagedUpdateGrantSettled settled;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            grant = await LockGrantAsync(db, grantId, cancellationToken).ConfigureAwait(false);
            settled = grant is null
                ? new StagedUpdateGrantSettled(StagedUpdateGrantSettlement.Pending, null, null)
                : await StagedUpdateGrant.SettleAsync(
                    grant, services.GetRequiredService<IActivePluginUpdates>(), services.GetRequiredService<IDeploymentConsentStore>(),
                    clock.UtcNow, cancellationToken).ConfigureAwait(false);
            if (settled.Settlement != StagedUpdateGrantSettlement.Pending)
            {
                owner.EnsureOwner();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (grant is null) return settled;

        if (settled.Settlement == StagedUpdateGrantSettlement.Kept)
            LogPluginGrantUpdateEndedBut(logger, grant.PluginTypeId, settled.ToVersion, settled.Outcome);

        if (settled.Settlement == StagedUpdateGrantSettlement.Restored)
        {
            try
            {
                await AnnounceRestoreAsync(services, grant, settled, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Plugin grant of {PluginTypeId}: the grant in force before the update to {Version} is back, but its audit or workload reconcile nudge was lost.",
                    grant.PluginTypeId, settled.ToVersion);
            }
        }

        return settled;
    }

    private async Task AnnounceRestoreAsync(
        IServiceProvider services, Reeve.Domain.Entities.PluginGrant grant, StagedUpdateGrantSettled settled,
        CancellationToken cancellationToken)
    {
        LogPluginGrantUpdateEndedGrant(logger, grant.PluginTypeId, settled.ToVersion, settled.Outcome);
        await services.GetRequiredService<IAuditWriter>().WriteAsync(
            StagedUpdateGrant.RestoredAudit(grant, null, settled.ToVersion, settled.Outcome ?? StagedUpdateGrant.NotObservedOutcome),
            cancellationToken).ConfigureAwait(false);

        if (services.GetService<IWorkloadConsentEnforcer>() is { } consentEnforcer)
        {
            try
            {
                await consentEnforcer.EnforceModuleAsync(grant.PluginTypeId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Enforcing workload consent after the grant of '{PluginTypeId}' was restored failed.", grant.PluginTypeId);
            }
        }

        await services.GetRequiredService<IClusterBus>().PublishAsync(
            ClusterChannels.WorkloadReconcileRequest,
            new WorkloadReconcileRequestMessage(InstanceId: null, Reason: "ConsentChanged"),
            cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin grant of {PluginTypeId}: the update to {Version} ended {Outcome}, but the grant was changed after the update was staged; it is kept.")]
    private static partial void LogPluginGrantUpdateEndedBut(ILogger logger, string pluginTypeId, string? version, string? outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin grant of {PluginTypeId}: the update to {Version} ended {Outcome}; the grant in force before it is back.")]
    private static partial void LogPluginGrantUpdateEndedGrant(ILogger logger, string pluginTypeId, string? version, string? outcome);
}
