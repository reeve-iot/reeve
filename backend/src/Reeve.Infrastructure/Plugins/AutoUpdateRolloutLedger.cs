using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class AutoUpdateRolloutLedger(
    IActivePluginUpdates updates,
    IAuditWriter audit,
    ILogger logger,
    ISystemClock clock,
    int maxAttempts)
{
    private const string AutoUpdateSubscriptionEntityType = "PluginAutoUpdateSubscription";

    private const string AutoUpdateAppliedAction = "plugin.autoupdate.applied";

    private readonly int budget = Math.Max(1, maxAttempts);

    public async Task<bool> SettleAsync(PluginAutoUpdateSubscription sub, string baseline, CancellationToken cancellationToken)
    {
        if (sub.AutoUpdateAttemptStartedUtc is not { } since || sub.AutoUpdateAttemptVersion is not { } version)
        {
            return true;
        }

        var outcome = await updates.RolloutOutcomeAsync(sub.PluginTypeId, version, since, cancellationToken);
        if (outcome is null)
        {
            sub.EndAttempt();
            logger.LogWarning(
                "Plugin auto-update: subscription {SubId} lost track of its rollout of {Version}; the candidate is tried again.",
                sub.Id, version);
            return true;
        }

        switch (outcome.State)
        {
            case PluginUpdateOutcomeState.InProgress:
                if (await updates.ForTypeAsync(sub.PluginTypeId, cancellationToken) is { } rolling)
                {
                    if (await ReadPhaseBudgetAsync(sub.Id, cancellationToken) is not { } phaseBudget)
                    {
                        return false;
                    }

                    if (!rolling.IsProgressing(clock.UtcNow, phaseBudget))
                    {
                        await ReportStalledAsync(sub, outcome.ToVersion, rolling, cancellationToken);
                    }
                }

                return false;

            case PluginUpdateOutcomeState.Completed:
                await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
                    new { sub.PluginTypeId, oldVersion = outcome.FromVersion, newVersion = outcome.ToVersion, success = true }),
                    cancellationToken);
                sub.ResetAttempts();
                return true;

            case PluginUpdateOutcomeState.Abandoned:
                if (!await AutoUpdateDecline.RecordAsync(audit, clock, sub, outcome.ToVersion, baseline, cancellationToken))
                {
                    sub.ResetAttempts();
                }

                return false;

            default:
                await FailAsync(sub, outcome, baseline, cancellationToken);
                return false;
        }
    }

    public async Task<TimeSpan?> ReadPhaseBudgetAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            return await updates.PhaseBudgetAsync(cancellationToken);
        }
        catch (Exception exception) when (BackendClusterFaults.IsUnreadable(exception))
        {
            LogPhaseBudgetUnreadable(logger, subscriptionId, exception);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin auto-update: subscription {SubscriptionId} skips its stall check because the backend cluster cannot be read.")]
    private static partial void LogPhaseBudgetUnreadable(ILogger logger, Guid subscriptionId, Exception exception);

    public async Task ReportStalledAsync(
        PluginAutoUpdateSubscription sub, string attemptedVersion, ActivePluginUpdate rolling, CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Plugin auto-update: subscription {SubId} cannot take {Version}: the update to {Rolling} has made no progress since {Since:O}",
            sub.Id, attemptedVersion, rolling.ToVersion, rolling.LastProgressUtc);
        await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, attemptedVersion, success = false, reason = PluginRepositoryService.UpdateStalledReason }),
            cancellationToken);
    }

    private async Task FailAsync(
        PluginAutoUpdateSubscription sub, PluginUpdateOutcome outcome, string baseline, CancellationToken cancellationToken)
    {
        var undone = outcome.State == PluginUpdateOutcomeState.RolledBack;
        var reason = undone ? PluginAnomalyCodes.UpdateRolledBack : PluginAnomalyCodes.UpdateRollbackFailed;
        var attempt = undone ? sub.AutoUpdateAttempts : Math.Max(sub.AutoUpdateAttempts, budget);
        await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
            new
            {
                sub.PluginTypeId,
                attemptedVersion = outcome.ToVersion,
                success = false,
                reason,
                detail = outcome.Detail,
                attempt,
                maxAttempts = budget,
            }),
            cancellationToken);

        if (!AutoUpdateMatcher.Permits(sub.Mode, baseline, outcome.ToVersion))
        {
            sub.ResetAttempts();
            return;
        }

        sub.EndAttempt();
        if (!undone)
        {
            sub.ExhaustAttempts(budget);
        }

        if (!await ParkIfExhaustedAsync(sub, outcome.ToVersion, reason, outcome.FromVersion, outcome.Detail, cancellationToken))
        {
            LogPluginAutoUpdateSubscriptionRollout(logger, sub.Id, outcome.ToVersion, reason, sub.AutoUpdateAttempts, budget);
        }
    }

    private async Task<bool> ParkIfExhaustedAsync(
        PluginAutoUpdateSubscription sub, string version, string reason, string? previous, string? detail, CancellationToken cancellationToken)
    {
        if (!sub.HasExhaustedAttempts(version, budget))
        {
            return false;
        }

        if (string.Equals(sub.PendingApprovalVersion, version, StringComparison.Ordinal))
        {
            return true;
        }

        var anomalies = JsonSerializer.Serialize(new[]
        {
            new { Code = reason, Severity = PluginAnomalySeverity.Critical, Previous = previous, Candidate = (string?)version },
        });
        await audit.WriteAsync(new AuditEntry(null, "plugin.autoupdate.blocked", AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, newVersion = version, reason, attempts = sub.AutoUpdateAttempts, detail }),
            cancellationToken);
        sub.SetPendingApproval(version, anomalies, clock.UtcNow);
        logger.LogWarning(
            "Plugin auto-update: subscription {SubId} parked {Version} for the operator after {Attempts} rollout(s) ({Reason}): {Detail}",
            sub.Id, version, sub.AutoUpdateAttempts, reason, detail);
        return true;
    }

    public async Task<bool> AdmitCandidateAsync(PluginAutoUpdateSubscription sub, string candidate, CancellationToken cancellationToken)
    {
        if (sub.AutoUpdateAttemptVersion is { } counted && !string.Equals(counted, candidate, StringComparison.Ordinal))
        {
            if (string.Equals(sub.PendingApprovalVersion, counted, StringComparison.Ordinal))
            {
                await audit.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded", AutoUpdateSubscriptionEntityType, sub.Id,
                    new { sub.PluginTypeId, parkedVersion = counted, newerCandidate = candidate }),
                    cancellationToken);
                sub.ClearPendingApproval();
            }

            sub.ResetAttempts();
        }

        return !await ParkIfExhaustedAsync(
            sub, candidate, PluginAnomalyCodes.UpdateRolledBack, sub.BaselineVersion,
            "The attempts for this version were spent before its park was cleared.", cancellationToken);
    }

    public async Task AdoptStartedRolloutAsync(
        PluginAutoUpdateSubscription sub, string candidate, DateTimeOffset startedUtc, CancellationToken cancellationToken)
    {
        try
        {
            if (await updates.RolloutOutcomeAsync(sub.PluginTypeId, candidate, startedUtc, cancellationToken) is not null)
            {
                sub.BeginAttempt(candidate, startedUtc);
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} could not look for a rollout started before the fault.", sub.Id);
        }
    }

    public async Task RecordInstallReturnedAsync(
        PluginAutoUpdateSubscription sub, string candidate, string priorVersion, DateTimeOffset startedUtc,
        InstallPluginFromRepositoryResponse response, CancellationToken cancellationToken)
    {
        if (response.WorkloadUpdateIntentId is not null)
        {
            sub.BeginAttempt(candidate, startedUtc);
            sub.RecordCheck(clock.UtcNow);
            LogPluginAutoUpdateSubscriptionStaged(logger, sub.Id, candidate, sub.AutoUpdateAttempts, budget);
            return;
        }

        if (string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal))
        {
            return;
        }

        sub.RecordAppliedVersion(candidate, clock.UtcNow);
        sub.ResetAttempts();
        await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, oldVersion = priorVersion, newVersion = candidate, success = true }),
            cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} rollout of {Version} {Reason} (attempt {Attempt} of {Max}); it is tried again on a later pass.")]
    private static partial void LogPluginAutoUpdateSubscriptionRollout(ILogger logger, Guid subId, string version, string reason, int attempt, int max);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} staged {Version} (attempt {Attempt} of {Max}).")]
    private static partial void LogPluginAutoUpdateSubscriptionStaged(ILogger logger, Guid subId, string version, int attempt, int max);
}
