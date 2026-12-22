using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Operations;

internal sealed partial class PluginUpkeepGrants(
    ReeveDbContext db,
    IActivePluginUpdates updates,
    IDeploymentConsentStore consents,
    IWorkloadConsentEnforcer enforcer,
    IAuditWriter audit,
    IClusterBus bus,
    TimeProvider time,
    ILogger<PluginUpkeepGrants> logger)
{
    internal Func<Guid, CancellationToken, Task<PluginGrant?>> LockGrantAsync { get; init; } = (grantId, cancellationToken) =>
        db.PluginGrants
            .FromSql($"SELECT * FROM integration.plugin_grants WHERE \"Id\" = {grantId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> StagedWithoutOperationAsync(CancellationToken cancellationToken) =>
        await db.PluginGrants.AsNoTracking()
            .Where(grant => grant.UpdateRestorePointJson != null
                && !db.PluginOperations.Any(operation => operation.FinishedUtc == null && operation.PluginTypeId == grant.PluginTypeId))
            .Select(grant => grant.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> SettleOfTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var staged = await db.PluginGrants.AsNoTracking()
            .Where(grant => grant.UpdateRestorePointJson != null && grant.PluginTypeId == pluginTypeId)
            .Select(grant => grant.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var settled = true;
        foreach (var grantId in staged)
        {
            settled &= (await SettleAsync(grantId, TimeSpan.Zero, cancellationToken).ConfigureAwait(false)).Settlement
                != StagedUpdateGrantSettlement.Pending;
        }

        return settled;
    }

    public async Task<StagedUpdateGrantSettled> SettleAsync(Guid grantId, TimeSpan unobservedLimit, CancellationToken cancellationToken)
    {
        PluginGrant? grant;
        StagedUpdateGrantSettled settled;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            grant = await LockGrantAsync(grantId, cancellationToken).ConfigureAwait(false);
            if (grant?.UpdateRestorePointJson is null)
            {
                return new StagedUpdateGrantSettled(StagedUpdateGrantSettlement.Dropped, null, null);
            }

            settled = await StagedUpdateGrant.SettleAsync(grant, updates, consents, time.GetUtcNow(), unobservedLimit, cancellationToken).ConfigureAwait(false);
            if (settled.Settlement != StagedUpdateGrantSettlement.Pending)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (settled.Settlement == StagedUpdateGrantSettlement.Kept)
        {
            LogKept(logger, grant.PluginTypeId, settled.ToVersion, settled.Outcome);
        }

        if (settled.Settlement == StagedUpdateGrantSettlement.Restored)
        {
            await AnnounceRestoreAsync(grant, settled, cancellationToken).ConfigureAwait(false);
        }

        return settled;
    }

    private async Task AnnounceRestoreAsync(PluginGrant grant, StagedUpdateGrantSettled settled, CancellationToken cancellationToken)
    {
        LogRestored(logger, grant.PluginTypeId, settled.ToVersion, settled.Outcome);
        try
        {
            await audit.WriteAsync(
                StagedUpdateGrant.RestoredAudit(grant, null, settled.ToVersion, settled.Outcome ?? StagedUpdateGrant.NotObservedOutcome),
                cancellationToken).ConfigureAwait(false);
            await EnforceAsync(grant.PluginTypeId, cancellationToken).ConfigureAwait(false);
            await bus.PublishAsync(
                ClusterChannels.WorkloadReconcileRequest,
                new WorkloadReconcileRequestMessage(InstanceId: null, Reason: "ConsentChanged"),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotAnnounced(logger, grant.PluginTypeId, settled.ToVersion, exception);
        }
    }

    private async Task EnforceAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            await enforcer.EnforceModuleAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotEnforced(logger, pluginTypeId, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin grant of {PluginTypeId}: the update to {Version} ended {Outcome}, but the grant was changed after the update was staged; it is kept.")]
    private static partial void LogKept(ILogger logger, string pluginTypeId, string? version, string? outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin grant of {PluginTypeId}: the update to {Version} ended {Outcome}; the grant in force before it is back.")]
    private static partial void LogRestored(ILogger logger, string pluginTypeId, string? version, string? outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin grant of {PluginTypeId}: the grant in force before the update to {Version} is back, but its audit entry or the request to reconcile its workloads was lost.")]
    private static partial void LogNotAnnounced(ILogger logger, string pluginTypeId, string? version, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workload consent of '{PluginTypeId}' could not be enforced after its grant was put back.")]
    private static partial void LogNotEnforced(ILogger logger, string pluginTypeId, Exception exception);
}
