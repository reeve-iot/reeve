using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Workloads.Consent;

public interface IWorkloadConsentRenewalService
{
    Task<WorkloadConsentRenewalResponse> ReadAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task<WorkloadConsentRenewalResponse> RenewAsync(
        Guid actorUserId, string pluginTypeId, string requirementsFingerprint, CancellationToken cancellationToken);
}

public sealed class WorkloadConsentRenewalService(
    ReeveDbContext db,
    IDeploymentConsentStore consentStore,
    IWorkloadRequirementsService requirements,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadReconcileInputsProvider inputsProvider,
    IWorkloadConsentEnforcer consentEnforcer,
    IAuthorizationService authorization,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter,
    IClusterBus clusterBus,
    ISystemClock clock,
    ILogger<WorkloadConsentRenewalService> logger) : IWorkloadConsentRenewalService
{
    private const string ForbiddenAction = "plugin.workload_consent.forbidden";
    private const string FailedAction = "plugin.workload_consent.failed";
    private static readonly IReadOnlyDictionary<string, string?> NoValues = new Dictionary<string, string?>(StringComparer.Ordinal);

    public async Task<WorkloadConsentRenewalResponse> ReadAsync(string pluginTypeId, CancellationToken cancellationToken)
        => Response(pluginTypeId, await JudgeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false));

    public async Task<WorkloadConsentRenewalResponse> RenewAsync(
        Guid actorUserId, string pluginTypeId, string requirementsFingerprint, CancellationToken cancellationToken)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Renewing a workload consent is refused.");
        try
        {
            await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken).ConfigureAwait(false);
        }
        catch (PermissionDeniedException)
        {
            await AuditRefusalAsync(actorUserId, pluginTypeId, ForbiddenAction, "workloads_approve_required", cancellationToken).ConfigureAwait(false);
            throw;
        }

        var judged = await JudgeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (judged.Uncovered.Count == 0)
        {
            return Response(pluginTypeId, judged);
        }

        if (!string.Equals(requirementsFingerprint, judged.Fingerprint, StringComparison.Ordinal))
        {
            await AuditRefusalAsync(actorUserId, pluginTypeId, FailedAction, "requirements_changed", cancellationToken).ConfigureAwait(false);
            throw new WorkloadConsentRenewalRefusedException(
                WorkloadConsentRenewalRefusedException.RequirementsChanged,
                "What the workloads require changed since it was reviewed. Review it again.");
        }

        if (!judged.Renewable)
        {
            await AuditRefusalAsync(actorUserId, pluginTypeId, FailedAction, "reinstall_required", cancellationToken).ConfigureAwait(false);
            throw new WorkloadConsentRenewalRefusedException(
                WorkloadConsentRenewalRefusedException.ReinstallRequired,
                "A workload changed in a way only a reinstall of the plugin can consent to. Reinstall the plugin.");
        }

        if (judged.RequiresPrivilegedInstall)
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Consenting to a privileged workload is refused.");
        }

        await using var transaction = await PluginGrantWrites.LockUnlessUpdatingAsync(db, pluginTypeId, cancellationToken)
            .ConfigureAwait(false);
        judged = await JudgeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (judged.Uncovered.Count == 0 || !judged.Renewable
            || !string.Equals(requirementsFingerprint, judged.Fingerprint, StringComparison.Ordinal))
        {
            throw new WorkloadConsentRenewalRefusedException(
                WorkloadConsentRenewalRefusedException.RequirementsChanged,
                "What the workloads require changed since it was reviewed. Review it again.");
        }

        var grant = judged.Grant!;
        var toRecord = judged.Uncovered.ToDictionary(entry => entry.WorkloadId, entry => entry.ToRecord!, StringComparer.Ordinal);
        var recorded = await consentStore.WidenProfileAsync(grant.RepositoryId, grant.PluginTypeId, toRecord, clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);
        if (!recorded)
        {
            return Response(pluginTypeId, await JudgeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PluginGrantWrites.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.workload_consent.renewed", "PluginGrant", grant.Id, new
            {
                grant.PluginTypeId,
                requirementsFingerprint = judged.Fingerprint,
                workloads = judged.Uncovered.Select(entry => new
                {
                    entry.WorkloadId,
                    entry.Violations,
                    recorded = entry.ToRecord,
                }),
            }),
            cancellationToken).ConfigureAwait(false);

        try
        {
            await consentEnforcer.EnforceModuleAsync(grant.PluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Enforcing workload consent after renewing it for '{PluginTypeId}' failed.", grant.PluginTypeId);
        }

        await clusterBus.PublishConsentChangedAsync(cancellationToken).ConfigureAwait(false);

        return Response(pluginTypeId, await JudgeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false));
    }

    internal static string? ReinstallReason(WorkloadPrivilegeRequirements consented, WorkloadPrivilegeRequirements required)
    {
        if (consented.Kind != required.Kind) return "The workload kind changed; reinstall the plugin to consent to it.";
        if (!string.Equals(consented.UnsupportedPodPatchDigest, required.UnsupportedPodPatchDigest, StringComparison.Ordinal))
            return "The workload's unsupported pod patch changed; reinstall the plugin to consent to it.";
        if (consented.NetworkMode != required.NetworkMode)
            return "The workload's network mode changed; reinstall the plugin to consent to it.";
        return TypeWorkloadRequirementsJoin.Join(consented, required) is null
            ? "The workload's requirements cannot be combined with its recorded consent; reinstall the plugin to consent to them."
            : null;
    }

    private Task AuditRefusalAsync(Guid actorUserId, string pluginTypeId, string action, string reason, CancellationToken cancellationToken)
        => auditWriter.WriteAsync(
            new AuditEntry(actorUserId, action, "PluginType", null, new { pluginTypeId, reason }),
            cancellationToken);

    private sealed record UncoveredWorkload(
        string WorkloadId,
        WorkloadPrivilegeRequirements Required,
        WorkloadPrivilegeRequirements? ToRecord,
        string? Reason,
        IReadOnlyList<string> AttachmentNames,
        IReadOnlyList<string> Violations);

    private sealed record Judged(PluginGrant? Grant, IReadOnlyList<UncoveredWorkload> Uncovered)
    {
        public bool Renewable => Uncovered.All(entry => entry.ToRecord is not null);

        public bool RequiresPrivilegedInstall => Uncovered.Any(entry => entry.ToRecord is { } record && PrivilegedWideningJudge.Widens(record));

        public string? Fingerprint => Uncovered.Count == 0 ? null : WorkloadPrivilegeRequirementsPolicy.Fingerprint(
            Uncovered.ToDictionary(entry => entry.WorkloadId, entry => entry.ToRecord ?? entry.Required, StringComparer.Ordinal));
    }

    private async Task<Judged> JudgeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        if (!PluginTypeIdForm.IsCanonical(pluginTypeId)) throw new PluginTypeNotFoundException(pluginTypeId ?? string.Empty);
        var instanceIds = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId)
            .OrderBy(instance => instance.CreatedAtUtc).ThenBy(instance => instance.Id)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var grant = await consentStore.GetEffectiveGrantAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        if (grant?.ConsentedProfile is not { } profile || !DeploymentGrantPrecedence.PermitsDeployment(grant))
        {
            return new Judged(grant, []);
        }

        var members = new List<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>>();
        var rowsByWorkload = new Dictionary<string, WorkloadInstance>(StringComparer.Ordinal);
        foreach (var instanceId in instanceIds)
        {
            var rows = await workloadInstances.ListByPluginInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows.Where(row => row.State != WorkloadInstanceState.Terminating))
            {
                var read = await requirements.ForParameterEditAsync(row.Id, NoValues, cancellationToken).ConfigureAwait(false);
                if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
                    || !facts.After.TryGetValue(row.WorkloadId, out var desired))
                {
                    continue;
                }

                members.Add(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [row.WorkloadId] = desired });
                rowsByWorkload.TryAdd(row.WorkloadId, row);
            }
        }

        var required = TypeWorkloadRequirementsJoin.JoinJudgedMembers(members, pluginTypeId, logger);
        var uncovered = new List<UncoveredWorkload>();
        foreach (var (workloadId, desired) in required.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!profile.Workloads.TryGetValue(workloadId, out var consented) || consented.Covers(desired, out var violations))
            {
                continue;
            }

            var reason = ReinstallReason(consented, desired);
            var toRecord = reason is null ? TypeWorkloadRequirementsJoin.Join(consented, desired) : null;
            var row = rowsByWorkload[workloadId];
            var inputs = await inputsProvider.GetInputsAsync(row, cancellationToken).ConfigureAwait(false);
            var attachmentNames = inputs.Inputs is { } resolvedInputs
                ? ConsentedAttachmentNames.Applied(resolvedInputs.WorkloadManifest, row.GetResolvedParameters())
                : [];
            uncovered.Add(new UncoveredWorkload(workloadId, desired, toRecord, reason, attachmentNames, violations));
        }

        return new Judged(grant, uncovered);
    }

    private static WorkloadConsentRenewalResponse Response(string pluginTypeId, Judged judged) => new()
    {
        PluginTypeId = pluginTypeId,
        Workloads = judged.Uncovered.Select(entry => new WorkloadConsentRenewalWorkload
        {
            WorkloadId = entry.WorkloadId,
            Privileges = ConsentPrivilegeCatalog.Project(entry.Required, entry.AttachmentNames),
            Uncovered = entry.Violations,
            ReinstallReason = entry.Reason,
        }).ToList(),
        RequirementsFingerprint = judged.Fingerprint,
        Renewable = judged.Uncovered.Count > 0 && judged.Renewable,
        RequiresPrivilegedInstall = judged.RequiresPrivilegedInstall,
    };
}
