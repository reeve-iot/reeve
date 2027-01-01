using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class AutoUpdateRolloutLedger(
    IAuditWriter audit,
    ILogger logger,
    ISystemClock clock,
    int maxAttempts)
{
    private const string AutoUpdateSubscriptionEntityType = "PluginAutoUpdateSubscription";

    private const string AutoUpdateAppliedAction = "plugin.autoupdate.applied";

    private readonly int budget = Math.Max(1, maxAttempts);

    public async Task BookAsync(
        PluginAutoUpdateSubscription sub, PluginOperation operation, string baseline, CancellationToken cancellationToken)
    {
        if (operation.ToVersion is not { } version || operation.Outcome is not { } outcome)
        {
            return;
        }

        var booking = outcome switch
        {
            PluginOperationOutcome.Completed when operation.IsSubscriptionAttempt => AppliedAsync(sub, operation.FromVersion, version, cancellationToken),
            PluginOperationOutcome.RolledBack when operation.IsSubscriptionAttempt =>
                FailAsync(sub, operation, version, PluginAnomalyCodes.UpdateRolledBack, spendsBudget: false, baseline, cancellationToken),
            PluginOperationOutcome.RollbackFailed or PluginOperationOutcome.LastStepFailed when operation.IsSubscriptionAttempt =>
                FailAsync(sub, operation, version, PluginAnomalyCodes.UpdateRollbackFailed, spendsBudget: true, baseline, cancellationToken),
            PluginOperationOutcome.Abandoned => DeclineAsync(sub, operation.IsSubscriptionAttempt, version, baseline, cancellationToken),
            PluginOperationOutcome.Completed or PluginOperationOutcome.RolledBack or PluginOperationOutcome.RollbackFailed
                or PluginOperationOutcome.LastStepFailed or PluginOperationOutcome.Interrupted or PluginOperationOutcome.Failed =>
                Task.CompletedTask,
            _ => throw new InvalidOperationException($"Unknown operation outcome {outcome}."),
        };
        await booking;
    }

    private async Task AppliedAsync(
        PluginAutoUpdateSubscription sub, string? oldVersion, string newVersion, CancellationToken cancellationToken)
    {
        await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, oldVersion, newVersion, success = true }),
            cancellationToken);
        sub.ResetAttempts();
    }

    private async Task DeclineAsync(
        PluginAutoUpdateSubscription sub, bool isAttempt, string version, string baseline, CancellationToken cancellationToken)
    {
        if (!await AutoUpdateDecline.RecordAsync(audit, clock, sub, version, baseline, cancellationToken) && isAttempt)
        {
            sub.ResetAttempts();
        }
    }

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
        PluginAutoUpdateSubscription sub, PluginOperation operation, string version, string reason, bool spendsBudget,
        string baseline, CancellationToken cancellationToken)
    {
        sub.CountAttempt(version);
        var attempt = spendsBudget ? Math.Max(sub.AutoUpdateAttempts, budget) : sub.AutoUpdateAttempts;
        await audit.WriteAsync(new AuditEntry(null, AutoUpdateAppliedAction, AutoUpdateSubscriptionEntityType, sub.Id,
            new
            {
                sub.PluginTypeId,
                attemptedVersion = version,
                success = false,
                reason,
                detail = operation.Reason,
                attempt,
                maxAttempts = budget,
            }),
            cancellationToken);

        if (!AutoUpdateMatcher.Permits(sub.Mode, baseline, version))
        {
            sub.ResetAttempts();
            return;
        }

        if (spendsBudget)
        {
            sub.ExhaustAttempts(budget);
        }

        if (!await ParkIfExhaustedAsync(sub, version, reason, operation.FromVersion, operation.Reason, cancellationToken))
        {
            LogPluginAutoUpdateSubscriptionRollout(logger, sub.Id, version, reason, sub.AutoUpdateAttempts, budget);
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

    public async Task RecordInstallReturnedAsync(
        PluginAutoUpdateSubscription sub, string candidate, string priorVersion,
        InstallPluginFromRepositoryResponse response, CancellationToken cancellationToken)
    {
        if (response.WorkloadUpdateIntentId is not null)
        {
            sub.RecordCheck(clock.UtcNow);
            LogPluginAutoUpdateSubscriptionStaged(logger, sub.Id, candidate, sub.AttemptNumberOf(candidate), budget);
            return;
        }

        if (string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal))
        {
            return;
        }

        sub.RecordAppliedVersion(candidate, clock.UtcNow);
        await AppliedAsync(sub, priorVersion, candidate, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} rollout of {Version} {Reason} (attempt {Attempt} of {Max}); it is tried again on a later pass.")]
    private static partial void LogPluginAutoUpdateSubscriptionRollout(ILogger logger, Guid subId, string version, string reason, int attempt, int max);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} staged {Version} (attempt {Attempt} of {Max}).")]
    private static partial void LogPluginAutoUpdateSubscriptionStaged(ILogger logger, Guid subId, string version, int attempt, int max);
}
