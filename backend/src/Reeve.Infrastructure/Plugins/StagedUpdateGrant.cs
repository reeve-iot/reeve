using Microsoft.Extensions.Logging;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins;

internal enum StagedUpdateGrantSettlement
{
    Pending,
    Dropped,
    Restored,
    Kept,
}

internal readonly record struct StagedUpdateGrantSettled(
    StagedUpdateGrantSettlement Settlement, string? ToVersion, string? Outcome);

internal static partial class StagedUpdateGrant
{
    internal const string RestoredAuditAction = "plugin.permissions.restored";
    internal const string NotObservedOutcome = "NotObserved";
    internal static readonly TimeSpan UnobservedRolloutLimit = TimeSpan.FromHours(1);

    internal static async Task<StagedUpdateGrantSettled> SettleAsync(
        PluginGrant grant,
        IActivePluginUpdates updates,
        IDeploymentConsentStore consent,
        DateTimeOffset now,
        TimeSpan unobservedLimit,
        CancellationToken cancellationToken)
    {
        if (grant.UpdateRestorePointJson is null) return new(StagedUpdateGrantSettlement.Pending, null, null);

        if (grant.PendingUpdateRestorePoint() is not { } point)
        {
            var stored = grant.UpdateRestorePoint();
            grant.ForgetUpdateRestorePoint();
            return new(StagedUpdateGrantSettlement.Dropped, stored?.ToVersion, null);
        }

        if (await updates.ForTypeAsync(grant.PluginTypeId, cancellationToken) is not null)
            return new(StagedUpdateGrantSettlement.Pending, point.ToVersion, PluginUpdateOutcomeState.InProgress.ToString());

        var outcome = await updates.RolloutOutcomeAsync(grant.PluginTypeId, point.ToVersion, point.TakenAtUtc, cancellationToken);
        if (outcome?.State == PluginUpdateOutcomeState.InProgress
            || (outcome is null && now - point.TakenAtUtc < unobservedLimit))
            return new(StagedUpdateGrantSettlement.Pending, point.ToVersion, outcome?.State.ToString());

        if (outcome?.State == PluginUpdateOutcomeState.Completed)
        {
            grant.ForgetUpdateRestorePoint();
            return new(StagedUpdateGrantSettlement.Dropped, point.ToVersion, outcome.State.ToString());
        }

        var ended = outcome?.State.ToString() ?? NotObservedOutcome;
        await RestoreConsentBeforeUpdateAsync(consent, grant, point, now, cancellationToken);
        return grant.RestoreBeforeUpdate(now)
            ? new(StagedUpdateGrantSettlement.Restored, point.ToVersion, ended)
            : new(StagedUpdateGrantSettlement.Kept, point.ToVersion, ended);
    }

    private static async Task RestoreConsentBeforeUpdateAsync(
        IDeploymentConsentStore consent, PluginGrant grant, PluginGrantUpdateRestorePoint point, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (point.StagedConsent is not { } staged || point.PriorConsent is not { } prior) return;

        var current = await consent.GetProfileAsync(grant.RepositoryId, grant.PluginTypeId, cancellationToken);
        if (!string.Equals(ConsentColumnJson.SerializeProfileOrEmpty(current), staged, StringComparison.Ordinal)) return;

        await consent.SetProfileAsync(
            grant.RepositoryId, grant.PluginTypeId, ConsentColumnJson.DeserializeProfile(prior), now, cancellationToken);
    }

    internal static AuditEntry RestoredAudit(PluginGrant grant, Guid? actorUserId, string? toVersion, string outcome)
        => new(actorUserId, RestoredAuditAction, "PluginGrant", grant.Id, new
        {
            grant.PluginTypeId,
            toVersion,
            outcome,
            grantedCodes = grant.GrantedCodes(),
            grantedDeviceTypes = grant.GrantedDeviceTypes(),
            grantedHosts = grant.GrantedHosts(),
        });

    internal static async Task UndoUnlessStartedAsync(
        PluginGrant grant,
        PluginGrantBeforeStagedUpdate before,
        IActivePluginUpdates updates,
        Func<CancellationToken, Task> save,
        IAuditWriter audit,
        Guid? actorUserId,
        string toVersion,
        ILogger logger)
    {
        try
        {
            if (grant.PendingUpdateRestorePoint() is { } point
                && await updates.RolloutOutcomeAsync(grant.PluginTypeId, point.ToVersion, point.TakenAtUtc, CancellationToken.None) is not null)
            {
                LogGrantSettlementWaitsForRollout(logger, grant.PluginTypeId, toVersion);
                return;
            }

            grant.UndoStagedUpdate(before);
            await save(CancellationToken.None);
            await audit.WriteAsync(RestoredAudit(grant, actorUserId, toVersion, "not_staged"), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin grant of {PluginTypeId}: the update to {Version} was not staged and the grant in force before it could not be written back.",
                grant.PluginTypeId, toVersion);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin grant of {PluginTypeId}: the update to {Version} failed after its rollout started; the grant is settled when the rollout ends.")]
    private static partial void LogGrantSettlementWaitsForRollout(ILogger logger, string pluginTypeId, string version);
}
