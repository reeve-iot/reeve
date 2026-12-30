using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public enum WorkloadConsentMaterializeOutcome
{
    Materialized = 0,

    NotDeclared = 1,

    NotAccepted = 2,

    Refused = 3,

    Held = 4,
}

public sealed record WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome Outcome, string? Message = null)
{
    public IReadOnlyList<string> Uncovered { get; init; } = [];
}

public interface IWorkloadConsentEnforcer
{
    Task<WorkloadConsentMaterializeResult> MaterializeAsync(
        Guid moduleInstanceId,
        IReadOnlyDictionary<string, string?> parameters,
        bool suppressReconcileNudge,
        CancellationToken cancellationToken);

    Task<WorkloadConsentMaterializeResult> JudgeInstallAsync(
        string moduleId,
        IReadOnlyDictionary<string, string?> parameters,
        CancellationToken cancellationToken);

    Task EnforceModuleAsync(string moduleId, CancellationToken cancellationToken);

    Task EnforceInstanceAsync(Guid moduleInstanceId, CancellationToken cancellationToken);

    Task EnforceAllAsync(CancellationToken cancellationToken);

    Task RetryHeldAsync(CancellationToken cancellationToken);
}

public sealed partial class WorkloadConsentEnforcer(
    ReeveDbContext db,
    IDeploymentConsentStore consentStore,
    IWorkloadRequirementsService requirements,
    IWorkloadLifecycleService lifecycle,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadReconcileInputsProvider inputsProvider,
    IActiveWorkloadIntentProvider activeIntents,
    IWorkloadProviderSwitchGate switchGate,
    IAttachmentPinBuilder attachmentPins,
    IWorkloadDiagnosticsSinkFactory diagnostics,
    IOpenAlertReader openAlerts,
    ILogger<WorkloadConsentEnforcer> logger) : IWorkloadConsentEnforcer
{
    private static readonly IReadOnlyDictionary<string, string?> NoValues = new Dictionary<string, string?>(StringComparer.Ordinal);

    public async Task<WorkloadConsentMaterializeResult> MaterializeAsync(
        Guid moduleInstanceId,
        IReadOnlyDictionary<string, string?> parameters,
        bool suppressReconcileNudge,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var found = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == moduleInstanceId)
            .Select(instance => new { instance.PluginTypeId, instance.IsEnabled })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var moduleId = found?.PluginTypeId;
        if (found is null || string.IsNullOrWhiteSpace(moduleId))
        {
            return new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.NotDeclared, "No such plugin instance.");
        }

        var judged = await JudgeCoverageAsync(moduleId, parameters, cancellationToken).ConfigureAwait(false);
        if (judged.Refusal is { } refusal)
        {
            if (refusal.Outcome == WorkloadConsentMaterializeOutcome.NotAccepted)
            {
                LogConsentDoesNotCover(logger, moduleInstanceId, moduleId, refusal.Message);
            }

            return refusal;
        }

        var (source, _, facts, grant) = judged.Covered!.Value;
        var pins = await attachmentPins.PinsAsync(ConsentedOperatorNetworkNames(facts.After, grant.ConsentedProfile!), cancellationToken)
            .ConfigureAwait(false);
        var result = await lifecycle.MaterializeAsync(
            new WorkloadGroupInstall
            {
                GroupInstanceId = moduleInstanceId,
                GroupId = moduleId,
                SourceKey = source.SourceKey,
                Version = source.Version,
                Parameters = parameters,
                AttachmentPins = pins,
                RequirementsFingerprint = facts.Fingerprint,
                SuppressReconcileNudge = suppressReconcileNudge || !found.IsEnabled,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Outcome == WorkloadMaterializeOutcome.Materialized && !found.IsEnabled)
        {
            await SuspendAsync(moduleInstanceId, cancellationToken).ConfigureAwait(false);
        }

        return result.Outcome switch
        {
            WorkloadMaterializeOutcome.Materialized => new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.Materialized),
            WorkloadMaterializeOutcome.NotDeclared => new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.NotDeclared, result.Message),
            _ => new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.Refused, result.Message),
        };
    }

    public async Task<WorkloadConsentMaterializeResult> JudgeInstallAsync(
        string moduleId,
        IReadOnlyDictionary<string, string?> parameters,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentNullException.ThrowIfNull(parameters);
        var judged = await JudgeCoverageAsync(moduleId, parameters, cancellationToken).ConfigureAwait(false);
        return judged.Refusal ?? new WorkloadConsentMaterializeResult(WorkloadConsentMaterializeOutcome.Materialized);
    }

    private async Task<CoverageJudgement> JudgeCoverageAsync(
        string moduleId,
        IReadOnlyDictionary<string, string?> parameters,
        CancellationToken cancellationToken)
    {
        if (await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
        {
            return CoverageJudgement.Refused(
                WorkloadConsentMaterializeOutcome.Held, $"A switch to the workload provider '{pending.DeclaredTarget}' is pending.");
        }

        var source = await WorkloadInstallSource.ResolveAsync(db, moduleId, cancellationToken).ConfigureAwait(false);
        var read = await requirements.ForInstallAsync(
            new WorkloadInstallRequirementsQuery
            {
                GroupId = moduleId,
                SourceKey = source.SourceKey,
                Version = source.Version,
                Parameters = parameters,
            },
            cancellationToken).ConfigureAwait(false);
        switch (read.Status)
        {
            case WorkloadRequirementsStatus.NotFound:
                return CoverageJudgement.Refused(WorkloadConsentMaterializeOutcome.NotDeclared, read.Message);
            case WorkloadRequirementsStatus.Invalid:
            case WorkloadRequirementsStatus.HostRefused:
                return CoverageJudgement.Refused(WorkloadConsentMaterializeOutcome.Refused, read.Message);
        }

        if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts })
        {
            return CoverageJudgement.Refused(
                WorkloadConsentMaterializeOutcome.Refused, read.Message ?? $"The requirements read answered {read.Status}.");
        }

        var grant = await consentStore.GetEffectiveGrantAsync(moduleId, cancellationToken).ConfigureAwait(false);
        var violations = Uncovered(facts.After, grant?.ConsentedProfile);
        return violations.Count > 0
            ? CoverageJudgement.Refused(WorkloadConsentMaterializeOutcome.NotAccepted, string.Join("; ", violations), violations)
            : new CoverageJudgement(null, (source, read, facts, grant!));
    }

    private sealed record CoverageJudgement(
        WorkloadConsentMaterializeResult? Refusal,
        ((string SourceKey, string? Version) Source, WorkloadRequirementsResult Read, WorkloadRequirementsRead Facts, PluginGrant Grant)? Covered)
    {
        public static CoverageJudgement Refused(
            WorkloadConsentMaterializeOutcome outcome, string? message, IReadOnlyList<string>? uncovered = null)
            => new(new WorkloadConsentMaterializeResult(outcome, message) { Uncovered = uncovered ?? [] }, null);
    }

    public async Task EnforceAllAsync(CancellationToken cancellationToken)
    {
        var moduleIds = (await db.PluginInstances.AsNoTracking()
                .Select(instance => instance.PluginTypeId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToList();

        var unheld = new List<string>();
        foreach (var moduleId in moduleIds)
        {
            try
            {
                await EnforceModuleAsync(moduleId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    exception,
                    "Enforcing workload consent for '{ModuleId}' failed; its workloads are held by the host until an enforcement of the module completes.",
                    moduleId);
                if (!await TryHoldModuleAsync(moduleId, cancellationToken).ConfigureAwait(false))
                {
                    unheld.Add(moduleId);
                }
            }
        }

        if (unheld.Count > 0)
        {
            throw new WorkloadConsentHoldFailedException(unheld);
        }
    }

    private async Task<bool> TryHoldModuleAsync(string moduleId, CancellationToken cancellationToken)
    {
        try
        {
            var held = true;
            foreach (var instanceId in await ModuleInstanceIdsAsync(moduleId, cancellationToken).ConfigureAwait(false))
            {
                if (await activeIntents.GetActiveIntentIdAsync(instanceId, cancellationToken).ConfigureAwait(false) is not null)
                {
                    continue;
                }

                await diagnostics.Create(instanceId).RaiseAsync(ConsentUnchecked(moduleId), cancellationToken).ConfigureAwait(false);
                if (!await SuspendAsync(instanceId, cancellationToken).ConfigureAwait(false))
                {
                    logger.LogError("Holding plugin instance {InstanceId} of '{ModuleId}' did not converge after retries.", instanceId, moduleId);
                    held = false;
                }
            }

            return held;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Holding the workloads of '{ModuleId}' after its consent enforcement failed did not succeed.", moduleId);
            return false;
        }
    }

    public async Task RetryHeldAsync(CancellationToken cancellationToken)
    {
        var held = (await openAlerts.ListOpenAsync([DiagnosticKind], cancellationToken).ConfigureAwait(false))
            .Where(IsConsentUnchecked)
            .Select(alert => alert.Parameters.TryGetValue("pluginInstanceId", out var raw) && Guid.TryParse(raw, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        foreach (var instanceId in held)
        {
            try
            {
                await EnforceInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Checking the workload consent of held plugin instance {InstanceId} failed again; it stays held and the next pass retries.", instanceId);
            }
        }
    }

    internal const string DiagnosticKind = "workload.diagnostic";

    internal static bool IsConsentUnchecked(OpenAlertRef alert) =>
        alert.Parameters.TryGetValue("code", out var code)
        && string.Equals(code, PluginIssueAlerts.WorkloadConsentUncheckedCode, StringComparison.Ordinal);

    private static WorkloadDiagnostic ConsentUnchecked(string moduleId) => new()
    {
        Code = PluginIssueAlerts.WorkloadConsentUncheckedCode,
        Severity = WorkloadDiagnosticSeverity.Error,
        Message = $"The workload consent of '{moduleId}' could not be checked, so the host holds its workloads. The check is retried automatically and the hold lifts once it succeeds.",
        FixHint = "Nothing to do while the check is retried. If this alert stays, read the backend log for why the consent check fails.",
    };

    private async Task ClearConsentUncheckedAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            await diagnostics.Create(instanceId).ClearAsync(PluginIssueAlerts.WorkloadConsentUncheckedCode, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The consent of plugin instance {InstanceId} was checked, but its held-for-a-failed-check alert could not be cleared; the next retry clears it.", instanceId);
        }
    }

    private async Task<List<Guid>> ModuleInstanceIdsAsync(string moduleId, CancellationToken cancellationToken)
    {
        return await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == moduleId)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnforceModuleAsync(string moduleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        var instanceIds = await ModuleInstanceIdsAsync(moduleId, cancellationToken).ConfigureAwait(false);
        if (instanceIds.Count == 0)
        {
            return;
        }

        foreach (var instanceId in instanceIds)
        {
            if (await activeIntents.GetActiveIntentIdAsync(instanceId, cancellationToken).ConfigureAwait(false) is not null)
            {
                continue;
            }

            await EnforceInstanceAsync(instanceId, moduleId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task EnforceInstanceAsync(Guid moduleInstanceId, CancellationToken cancellationToken)
    {
        var moduleId = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == moduleInstanceId)
            .Select(instance => instance.PluginTypeId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            await ClearConsentUncheckedAsync(moduleInstanceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await activeIntents.GetActiveIntentIdAsync(moduleInstanceId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        await EnforceInstanceAsync(moduleInstanceId, moduleId, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnforceInstanceAsync(Guid instanceId, string moduleId, CancellationToken cancellationToken)
    {
        var initialRows = await workloadInstances.ListByPluginInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var instanceIds = initialRows.Select(row => row.Id).ToArray();
        if (instanceIds.Length == 0)
        {
            var grant = await consentStore.GetEffectiveGrantAsync(moduleId, cancellationToken).ConfigureAwait(false);
            if (grant?.ConsentedProfile is not null)
            {
                await MaterializeUnderHoldAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }

            await ClearConsentUncheckedAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        var judgedEveryRow = false;
        var completed = await WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstances,
            instanceIds,
            async () => await EnforceInstanceAttemptAsync(instanceId, moduleId, judged => judgedEveryRow = judged, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (!completed)
        {
            logger.LogError("Enforcing workload consent for plugin instance {InstanceId} did not converge after retries.", instanceId);
            return;
        }

        if (judgedEveryRow)
        {
            await ClearConsentUncheckedAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> EnforceInstanceAttemptAsync(
        Guid instanceId, string moduleId, Action<bool> judgedEveryRow, CancellationToken cancellationToken)
    {
        var grant = await consentStore.GetEffectiveGrantAsync(moduleId, cancellationToken).ConfigureAwait(false);
        var rows = await workloadInstances.ListByPluginInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            judgedEveryRow(true);
            if (grant?.ConsentedProfile is not null)
            {
                await MaterializeUnderHoldAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }

        var decisions = new List<(WorkloadInstance Row, WorkloadConsentDecision Decision)>();
        foreach (var row in rows.Where(row => row.State != WorkloadInstanceState.Terminating))
        {
            if (await DecideAsync(row, grant?.ConsentedProfile, cancellationToken).ConfigureAwait(false) is { } decision)
            {
                decisions.Add((row, decision));
            }
        }

        judgedEveryRow(decisions.Count == rows.Count(row => row.State != WorkloadInstanceState.Terminating));

        if (decisions.Any(d => d.Decision.Kind == WorkloadConsentDecisionKind.RevokePrivileged)
            && !rows.Any(row => row.IsReconcileFrozen))
        {
            logger.LogWarning(
                "Consent for privileged workloads of plugin instance {InstanceId} is gone; tearing them down, volumes retained.",
                instanceId);
            await lifecycle.BeginUninstallAsync(instanceId, WorkloadRetention.RetainAll, cancellationToken).ConfigureAwait(false);
            return await TeardownLandedAsync(rows, cancellationToken).ConfigureAwait(false);
        }

        var blocked = decisions.Where(d => d.Decision.Kind != WorkloadConsentDecisionKind.Allowed).ToList();
        var verdict = WorkloadRunDecision.Decide(await IsEnabledAsync(instanceId, cancellationToken).ConfigureAwait(false), blocked.Count > 0);
        switch (verdict)
        {
            case WorkloadRunVerdict.HoldDisabled:
                LogHoldingDisabledInstance(logger, instanceId);
                await lifecycle.SuspendAsync(instanceId, cancellationToken).ConfigureAwait(false);
                return true;
            case WorkloadRunVerdict.HoldConsent:
                logger.LogWarning(
                    "Suspending plugin instance {InstanceId}: {Reasons}.",
                    instanceId,
                    string.Join("; ", blocked.Select(d => $"'{d.Row.WorkloadId}' {d.Decision.Kind}"
                        + (d.Decision.Violations.Count > 0 ? $" ({string.Join(", ", d.Decision.Violations)})" : string.Empty))));
                await lifecycle.SuspendAsync(instanceId, cancellationToken).ConfigureAwait(false);
                return true;
        }

        if (decisions.Count == 0)
        {
            return true;
        }

        await lifecycle.ResumeAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsEnabledAsync(Guid instanceId, CancellationToken cancellationToken)
        => await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => instance.IsEnabled)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    private async Task<bool> SuspendAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var rowIds = (await workloadInstances.ListByPluginInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false))
            .Select(row => row.Id).ToArray();
        return await WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstances,
            rowIds,
            async () =>
            {
                await lifecycle.SuspendAsync(instanceId, cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task MaterializeUnderHoldAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var materialized = await MaterializeAsync(instanceId, NoValues, suppressReconcileNudge: false, cancellationToken)
            .ConfigureAwait(false);
        if (materialized.Outcome == WorkloadConsentMaterializeOutcome.Materialized)
        {
            LogWorkloadsMaterialized(logger, instanceId);
        }
    }

    private async Task<bool> TeardownLandedAsync(IReadOnlyList<WorkloadInstance> rows, CancellationToken cancellationToken)
    {
        foreach (var row in rows)
        {
            var stored = await workloadInstances.ReloadAsync(row.Id, cancellationToken).ConfigureAwait(false);
            if (stored is not null && !stored.IsReconcileFrozen && stored.State != WorkloadInstanceState.Terminating)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<WorkloadConsentDecision?> DecideAsync(
        WorkloadInstance row, ConsentedDeploymentProfile? profile, CancellationToken cancellationToken)
    {
        var inputsRead = await inputsProvider.GetInputsAsync(row, cancellationToken).ConfigureAwait(false);
        if (inputsRead.Refusal is { } refusal)
        {
            logger.LogWarning(
                "Consent for workload {InstanceId} was not judged: the host refused its bootstrap ({Reason}).",
                row.Id, refusal);
            return null;
        }

        if (inputsRead.Inputs is not { } inputs)
        {
            return null;
        }

        var read = await requirements.ForParameterEditAsync(row.Id, NoValues, cancellationToken).ConfigureAwait(false);
        if (read.Status == WorkloadRequirementsStatus.HostRefused)
        {
            logger.LogWarning(
                "Consent for workload {InstanceId} was not judged: the host refused its requirements ({Reason}).",
                row.Id, read.Message);
            return null;
        }

        if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
            || !facts.After.TryGetValue(row.WorkloadId, out var desired))
        {
            return null;
        }

        WorkloadPrivilegeRequirements? consented = null;
        profile?.Workloads.TryGetValue(row.WorkloadId, out consented);
        return WorkloadConsentGate.Evaluate(
            desired,
            consented,
            neverDeployed: row.Provider is null,
            desiredIsPrivileged: WorkloadConsentGate.IsPrivileged(inputs.WorkloadManifest));
    }

    internal static IReadOnlyList<string> Uncovered(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required, ConsentedDeploymentProfile? profile)
    {
        if (profile is null)
        {
            return ["no consent is recorded"];
        }

        var reasons = new List<string>();
        foreach (var (workloadId, desired) in required.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            profile.Workloads.TryGetValue(workloadId, out var consented);
            var decision = WorkloadConsentGate.Evaluate(desired, consented, neverDeployed: true, desiredIsPrivileged: false);
            if (decision.Kind != WorkloadConsentDecisionKind.Allowed)
            {
                reasons.Add(decision.Violations.Count > 0
                    ? $"'{workloadId}': {string.Join(", ", decision.Violations)}"
                    : $"'{workloadId}': no consent is recorded");
            }
        }

        return reasons;
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ConsentedOperatorNetworkNames(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required, ConsentedDeploymentProfile profile)
        => required
            .Where(entry => entry.Value.NetworkMode == WorkloadNetworkMode.OperatorNetwork
                            && profile.AttachmentNames.GetValueOrDefault(entry.Key) is { Count: > 0 })
            .ToDictionary(entry => entry.Key, entry => profile.AttachmentNames[entry.Key], StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workloads of plugin instance {InstanceId} ('{ModuleId}') are not materialized: the recorded consent does not cover them ({Violations}).")]
    private static partial void LogConsentDoesNotCover(ILogger logger, Guid instanceId, string moduleId, string? violations);

    [LoggerMessage(Level = LogLevel.Information, Message = "Holding the workloads of disabled plugin instance {InstanceId}.")]
    private static partial void LogHoldingDisabledInstance(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Materialized the workloads of plugin instance {InstanceId}: consent now covers them.")]
    private static partial void LogWorkloadsMaterialized(ILogger logger, Guid instanceId);
}

public static class WorkloadInstallSource
{
    public static async Task<(string SourceKey, string? Version)> ResolveAsync(
        ReeveDbContext db, string moduleId, CancellationToken cancellationToken)
    {
        var grants = await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var precedence = DeploymentGrantPrecedence.Order(grants, moduleId);
        var grant = precedence.Count > 0 ? precedence[0] : null;
        if (grant is not null)
        {
            return (Key(grant.RepositoryId), grant.RepositoryId == PluginGrant.BundledRepositoryId ? null : grant.InstalledVersion);
        }

        var installation = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            moduleId);
        return installation is null
            ? (Key(PluginGrant.BundledRepositoryId), null)
            : (Key(installation.RepositoryId), installation.InstalledVersion);
    }

    public static string Key(Guid repositoryId) => repositoryId.ToString("D");
}
