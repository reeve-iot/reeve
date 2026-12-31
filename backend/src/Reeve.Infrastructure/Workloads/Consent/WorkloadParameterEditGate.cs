using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Secrets;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Workloads.Consent;

public enum WorkloadParameterEditGateOutcome
{
    Success = 0,
    NotFound = 1,
    Conflict = 2,
    ValidationFailed = 3,
    ApprovalRequired = 4,
    PreconditionFailed = 5,
    HostRefused = 6,
    ConcurrentWrite = 7,
    PermissionDenied = 8,
    ConsentNotRecorded = 9,
}

public sealed record WorkloadParameterEditGateResult(
    WorkloadParameterEditGateOutcome Outcome,
    Guid? ActiveIntentId = null,
    string? Error = null);

public interface IWorkloadParameterEditGate
{
    Task<WorkloadParameterEditGateResult> UpdateParametersAsync(
        Guid workloadInstanceId,
        IReadOnlyDictionary<string, string?> newValues,
        Guid? actorUserId,
        Func<Task<bool>> approveAuthorized,
        CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor);
}

public sealed partial class WorkloadParameterEditGate(
    ReeveDbContext db,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadReconcileInputsProvider inputsProvider,
    IActiveWorkloadIntentProvider activeIntents,
    IWorkloadRequirementsService requirements,
    IWorkloadParameterEditService editService,
    IWorkloadLifecycleService lifecycle,
    IDeploymentConsentStore consentStore,
    INetworkAttachmentEvaluator networkAttachmentEvaluator,
    INetworkAttachmentEnumerationService networkAttachmentEnumeration,
    IAttachmentPinBuilder attachmentPins,
    IPinnedNetworkDriftReader driftReader,
    IAuditWriter auditWriter,
    IAuthorizationService authorizationService,
    ISystemClock clock,
    ILogger<WorkloadParameterEditGate> logger,
    ISecretProviderRegistry secretProviders,
    WorkloadParameterSecretCodec workloadParameterSecretCodec,
    IOptionsMonitor<SecretReferenceOptions> secretReferenceOptions,
    IDeploymentCapabilities capabilities,
    IWorkloadWriteTransaction writes,
    IWorkloadReconcileNudge reconcileNudge) : IWorkloadParameterEditGate
{
    internal const int WriteAttempts = 3;

    internal const string ReconcileReason = "workload-parameter-edit";

    internal const string ConsentNotRecordedError =
        "The consent for this change could not be stored, so nothing was changed. Try again; the backend log names the cause.";

    public async Task<WorkloadParameterEditGateResult> UpdateParametersAsync(
        Guid workloadInstanceId,
        IReadOnlyDictionary<string, string?> newValues,
        Guid? actorUserId,
        Func<Task<bool>> approveAuthorized,
        CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.WorkloadOperations, caller, "Editing workload parameters is refused.");
        ArgumentNullException.ThrowIfNull(newValues);
        ArgumentNullException.ThrowIfNull(approveAuthorized);

        var loadStep = await LoadAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (loadStep.Refusal is { } loadRefusal)
        {
            return loadRefusal;
        }

        var (instance, judged, inputs) = loadStep.Value!;

        if (ApplicationParameterRules.Refusal(instance.GroupId, newValues) is { } parameterRefusal)
        {
            return new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: parameterRefusal);
        }

        var secretStep = await ValidateSecretsAsync(instance, inputs, newValues, actorUserId, cancellationToken).ConfigureAwait(false);
        if (secretStep.Refusal is { } secretRefusal)
        {
            return secretRefusal;
        }

        var bindingChanges = secretStep.Value!;

        if (await activeIntents.GetActiveIntentIdAsync(instance.GroupInstanceId, cancellationToken).ConfigureAwait(false) is { } intentId)
        {
            return new(WorkloadParameterEditGateOutcome.Conflict, intentId);
        }

        var requirementsStep = await ReadRequirementsAsync(instance, newValues, cancellationToken).ConfigureAwait(false);
        if (requirementsStep.Refusal is { } requirementsRefusal)
        {
            return requirementsRefusal;
        }

        var (facts, after) = requirementsStep.Value!;

        var approvalStep = await DecideApprovalAsync(
            instance, inputs, newValues, facts, after, caller, approveAuthorized, cancellationToken).ConfigureAwait(false);
        if (approvalStep.Refusal is { } approvalRefusal)
        {
            return approvalRefusal;
        }

        var (posture, reaccept, needsApproval, consent, consentedNames) = approvalStep.Value!;

        var preparedStep = await PrepareWriteAsync(
            instance, inputs.WorkloadManifest, after, posture, reaccept, consentedNames, facts, cancellationToken).ConfigureAwait(false);
        if (preparedStep.Refusal is { } preparedRefusal)
        {
            return preparedRefusal;
        }

        var precondition = preparedStep.Value!;

        var record = needsApproval && consent is not null
            ? await PrepareConsentAsync(
                    instance, consent, after, ConsentedAttachmentNames.Of(inputs.WorkloadManifest, after, posture.NewResolved), cancellationToken)
                .ConfigureAwait(false)
            : null;
        var pending = new PendingEdit(instance, judged, newValues, actorUserId, precondition, reaccept, record);
        var result = await writes.RunAsync(
                () => StoreAsync(pending, cancellationToken),
                stored => stored.Outcome == WorkloadParameterEditGateOutcome.Success,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.Outcome != WorkloadParameterEditGateOutcome.Success)
        {
            return result;
        }

        await reconcileNudge.NudgeInstanceAsync(instance.Id, ReconcileReason, CancellationToken.None).ConfigureAwait(false);
        await AuditSecretBindingChangesAsync(actorUserId, instance.GroupInstanceId, instance.WorkloadId,
            bindingChanges, CancellationToken.None).ConfigureAwait(false);

        return result;
    }

    private async Task<WorkloadParameterEditGateResult> StoreAsync(PendingEdit pending, CancellationToken cancellationToken)
    {
        var writeStep = await WriteWithRetryAsync(
                pending.Instance, pending.Judged, pending.NewValues, pending.ActorUserId, pending.Precondition, cancellationToken)
            .ConfigureAwait(false);
        if (writeStep.Refusal is { } writeRefusal)
        {
            return writeRefusal;
        }

        var (written, instance) = writeStep.Value!;
        if (written.Outcome != WorkloadParameterEditOutcome.Success)
        {
            return new(Map(written.Outcome), written.ActiveIntentId, written.Error);
        }

        if (pending.Reaccept && pending.Precondition.AttachmentPins.Count == 0 && instance.ReadAttachmentPin().Value is not null
            && !await ClearPinAsync(instance, cancellationToken).ConfigureAwait(false))
        {
            return new(WorkloadParameterEditGateOutcome.ConcurrentWrite);
        }

        if (pending.Consent is { } record && !await StoreConsentAsync(instance.Id, record, cancellationToken).ConfigureAwait(false))
        {
            return new(WorkloadParameterEditGateOutcome.ConsentNotRecorded, Error: ConsentNotRecordedError);
        }

        return new(WorkloadParameterEditGateOutcome.Success);
    }

    private sealed record PendingEdit(
        WorkloadInstance Instance,
        JudgedRow Judged,
        IReadOnlyDictionary<string, string?> NewValues,
        Guid? ActorUserId,
        WorkloadWritePrecondition Precondition,
        bool Reaccept,
        ConsentRecord? Consent);

    private abstract record ConsentRecord(ConsentedDeploymentProfile Profile);

    private sealed record PluginConsentRecord(Guid SourceId, string PluginTypeId, ConsentedDeploymentProfile Profile)
        : ConsentRecord(Profile);

    private sealed record ApplicationConsentRecord(Guid ApplicationId, ConsentedDeploymentProfile Profile)
        : ConsentRecord(Profile);

    private readonly record struct Step<T>(T? Value, WorkloadParameterEditGateResult? Refusal)
        where T : class
    {
        public static Step<T> Proceed(T value) => new(value, null);

        public static Step<T> Refuse(WorkloadParameterEditGateResult refusal) => new(null, refusal);
    }

    private sealed record LoadedEdit(WorkloadInstance Instance, JudgedRow Judged, WorkloadReconcileInputs Inputs);

    private sealed record RequirementsFound(WorkloadRequirementsRead Facts, WorkloadPrivilegeRequirements After);

    private sealed record ApprovedEdit(
        NetworkPostureChange Posture,
        bool Reaccept,
        bool NeedsApproval,
        RecordedConsent? Consent,
        IReadOnlyList<string>? ConsentedNames);

    private sealed record RecordedConsent(
        ConsentedDeploymentProfile Profile,
        Reeve.Domain.Entities.PluginGrant? Grant);

    private sealed record WrittenEdit(WorkloadParameterEditResult Written, WorkloadInstance Instance);

    private async Task<Step<LoadedEdit>> LoadAsync(Guid workloadInstanceId, CancellationToken cancellationToken)
    {
        var instance = await workloadInstances.GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Step<LoadedEdit>.Refuse(new(WorkloadParameterEditGateOutcome.NotFound));
        }

        var judged = JudgedRow.Of(instance);

        var inputsRead = await inputsProvider.GetInputsAsync(instance, cancellationToken).ConfigureAwait(false);
        if (inputsRead.Refusal is { } hostRefusal)
        {
            return Step<LoadedEdit>.Refuse(new(WorkloadParameterEditGateOutcome.HostRefused, Error: hostRefusal));
        }

        if (inputsRead.Inputs is not { } inputs)
        {
            return Step<LoadedEdit>.Refuse(new(WorkloadParameterEditGateOutcome.NotFound));
        }

        return Step<LoadedEdit>.Proceed(new LoadedEdit(instance, judged, inputs));
    }

    private async Task<Step<IReadOnlyList<SecretReferenceBindingChange>>> ValidateSecretsAsync(
        WorkloadInstance instance,
        WorkloadReconcileInputs inputs,
        IReadOnlyDictionary<string, string?> newValues,
        Guid? actorUserId,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string?> priorParameters;
        IReadOnlyDictionary<string, string?> mergedParameters;
        IReadOnlyList<SecretReferenceBindingChange> bindingChanges;
        try
        {
            var effective = WorkloadSecretBindingPolicy.BuildCandidate(inputs.WorkloadManifest,
                instance.GetResolvedParameters(), newValues, workloadParameterSecretCodec);
            priorParameters = effective.Prior;
            mergedParameters = effective.Candidate;
            bindingChanges = WorkloadSecretBindingPolicy.Changes([inputs.WorkloadManifest], priorParameters, mergedParameters);
            if (bindingChanges.Count > 0)
            {
                if (actorUserId is not { } userId)
                    return Step<IReadOnlyList<SecretReferenceBindingChange>>.Refuse(new(WorkloadParameterEditGateOutcome.PermissionDenied,
                        Error: "A user is required to bind or unbind a workload secret reference."));
                await authorizationService.EnsurePermissionAsync(userId, Reeve.Domain.Permissions.PermissionCodes.SecretsBind, cancellationToken)
                    .ConfigureAwait(false);
            }
            WorkloadSecretBindingPolicy.ValidateReferences([inputs.WorkloadManifest], mergedParameters,
                secretProviders, workloadParameterSecretCodec);
            RequireSecretReferencesPolicy.ValidateWorkloadParameters(
                [inputs.WorkloadManifest], mergedParameters,
                priorParameters, secretReferenceOptions.CurrentValue.RequireReferences, secretProviders);
        }
        catch (Exception ex) when (ex is ArgumentException or SecretProviderException)
        {
            return Step<IReadOnlyList<SecretReferenceBindingChange>>.Refuse(new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: ex.Message));
        }

        return Step<IReadOnlyList<SecretReferenceBindingChange>>.Proceed(bindingChanges);
    }

    private async Task<Step<RequirementsFound>> ReadRequirementsAsync(
        WorkloadInstance instance,
        IReadOnlyDictionary<string, string?> newValues,
        CancellationToken cancellationToken)
    {
        var read = await requirements.ForParameterEditAsync(instance.Id, newValues, cancellationToken).ConfigureAwait(false);
        if (read.Status == WorkloadRequirementsStatus.NotFound)
        {
            return Step<RequirementsFound>.Refuse(new(WorkloadParameterEditGateOutcome.NotFound));
        }

        if (read.Status == WorkloadRequirementsStatus.HostRefused)
        {
            return Step<RequirementsFound>.Refuse(new(WorkloadParameterEditGateOutcome.HostRefused, Error: read.Message));
        }

        if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
            || !facts.After.TryGetValue(instance.WorkloadId, out var after))
        {
            return Step<RequirementsFound>.Refuse(new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: read.Message ?? "The parameter edit cannot be resolved."));
        }

        return Step<RequirementsFound>.Proceed(new RequirementsFound(facts, after));
    }

    private async Task<Step<ApprovedEdit>> DecideApprovalAsync(
        WorkloadInstance instance,
        WorkloadReconcileInputs inputs,
        IReadOnlyDictionary<string, string?> newValues,
        WorkloadRequirementsRead facts,
        WorkloadPrivilegeRequirements after,
        CapabilityCaller caller,
        Func<Task<bool>> approveAuthorized,
        CancellationToken cancellationToken)
    {
        var manifest = inputs.WorkloadManifest;
        var before = facts.Before?.GetValueOrDefault(instance.WorkloadId);
        var posture = NetworkPostureChange.Between(manifest, instance.GetResolvedParameters(), newValues, inputs.EffectiveProvider);
        var consent = await ReadConsentAsync(instance, cancellationToken).ConfigureAwait(false);
        WorkloadPrivilegeRequirements? consented = null;
        consent?.Profile.Workloads.TryGetValue(instance.WorkloadId, out consented);

        var consentedNames = consent?.Profile.AttachmentNames.GetValueOrDefault(instance.WorkloadId);
        var driftRefusal = await RefuseOnNetworkDriftAsync(instance, inputs, posture, consentedNames, cancellationToken).ConfigureAwait(false);
        if (driftRefusal is not null)
        {
            return Step<ApprovedEdit>.Refuse(driftRefusal);
        }

        var reaccept = posture.IsChange;

        var pathsChanged = before is null || !PathsEqual(before, after);
        var uncovered = consented is null || !consented.Covers(after, out _);
        var needsApproval = pathsChanged || reaccept || (uncovered && consent is not null);
        if (needsApproval && PrivilegedWideningJudge.Widens(after))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, caller, "Consenting to a privileged workload edit is refused.");
        }

        if (needsApproval && !await approveAuthorized().ConfigureAwait(false))
        {
            LogParameterEditRejected(logger, instance.Id, pathsChanged, posture.IsChange, uncovered);
            return Step<ApprovedEdit>.Refuse(new(WorkloadParameterEditGateOutcome.ApprovalRequired));
        }

        return Step<ApprovedEdit>.Proceed(new ApprovedEdit(posture, reaccept, needsApproval, consent, consentedNames));
    }

    private async Task<WorkloadParameterEditGateResult?> RefuseOnNetworkDriftAsync(
        WorkloadInstance instance,
        WorkloadReconcileInputs inputs,
        NetworkPostureChange posture,
        IReadOnlyList<string>? consentedNames,
        CancellationToken cancellationToken)
    {
        var drift = !posture.IsChange && posture.NewMode == WorkloadNetworkMode.OperatorNetwork
            ? await driftReader
                .ReadAsync(instance, NamesOnlyPin(consentedNames), inputs.EffectiveProvider.Id, cancellationToken)
                .ConfigureAwait(false)
            : null;
        return drift is not null
            ? new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: drift.Explanation)
            : null;
    }

    private async Task<Step<WorkloadWritePrecondition>> PrepareWriteAsync(
        WorkloadInstance instance,
        WorkloadManifest manifest,
        WorkloadPrivilegeRequirements after,
        NetworkPostureChange posture,
        bool reaccept,
        IReadOnlyList<string>? consentedNames,
        WorkloadRequirementsRead facts,
        CancellationToken cancellationToken)
    {
        var network = await NetworkGateAsync(manifest, after, posture, reaccept, cancellationToken)
            .ConfigureAwait(false);
        if (network.Refusal is { } refusal)
        {
            logger.LogWarning(
                "workloads.parameter_edit: instance={InstanceId} REFUSED by the day-2 network gate (checkId={CheckId}); nothing persisted.",
                instance.Id, network.CheckId);
            return Step<WorkloadWritePrecondition>.Refuse(new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: refusal));
        }

        var pinnedNames = reaccept ? posture.NewAttachments : consentedNames;
        var pins = after.NetworkMode == WorkloadNetworkMode.OperatorNetwork && pinnedNames is { Count: > 0 }
            ? await attachmentPins
                .PinsAsync(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [instance.WorkloadId] = pinnedNames }, cancellationToken)
                .ConfigureAwait(false)
            : new Dictionary<string, WorkloadAttachmentPin>(StringComparer.Ordinal);

        var precondition = new WorkloadWritePrecondition { RequirementsFingerprint = facts.Fingerprint, AttachmentPins = pins };
        return Step<WorkloadWritePrecondition>.Proceed(precondition);
    }

    private async Task<Step<WrittenEdit>> WriteWithRetryAsync(
        WorkloadInstance instance,
        JudgedRow judged,
        IReadOnlyDictionary<string, string?> newValues,
        Guid? actorUserId,
        WorkloadWritePrecondition precondition,
        CancellationToken cancellationToken)
    {
        WorkloadParameterEditResult written;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                written = await editService.UpdateParametersAsync(instance.Id, newValues, actorUserId, precondition, cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            catch (WorkloadConcurrencyConflictException conflict) when (conflict.EntityId == Guid.Empty || conflict.EntityId == instance.Id)
            {
                if (attempt >= WriteAttempts)
                {
                    logger.LogWarning(
                        conflict,
                        "workloads.parameter_edit: instance={InstanceId} lost the write race {Attempts} times; nothing written.",
                        instance.Id, attempt);
                    return Step<WrittenEdit>.Refuse(new(WorkloadParameterEditGateOutcome.ConcurrentWrite));
                }

                if (await workloadInstances.ReloadAsync(instance.Id, cancellationToken).ConfigureAwait(false) is not { } fresh)
                {
                    return Step<WrittenEdit>.Refuse(new(WorkloadParameterEditGateOutcome.NotFound));
                }

                if (!judged.Matches(fresh))
                {
                    LogParameterEditRaced(logger, instance.Id);
                    return Step<WrittenEdit>.Refuse(new(
                        WorkloadParameterEditGateOutcome.PreconditionFailed,
                        Error: "The workload was changed by someone else while the edit was applied; nothing was written. Reload and try again."));
                }

                instance = fresh;
            }
        }

        return Step<WrittenEdit>.Proceed(new WrittenEdit(written, instance));
    }

    private async Task AuditSecretBindingChangesAsync(Guid? actorUserId, Guid instanceId, string workloadId,
        IReadOnlyList<SecretReferenceBindingChange> changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            if (change.PreviousReference is { } previous)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", "PluginInstance", instanceId,
                    new { workload = workloadId, field = change.Field, reference = previous }), cancellationToken).ConfigureAwait(false);
            }
            if (change.CurrentReference is { } current)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", "PluginInstance", instanceId,
                    new { workload = workloadId, field = change.Field, reference = current }), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ClearPinAsync(WorkloadInstance instance, CancellationToken cancellationToken)
    {
        var stalePin = instance.ReadAttachmentPin().Value;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await lifecycle.PinAttachmentAsync(instance.Id, null, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (WorkloadConcurrencyConflictException conflict)
            {
                if (attempt >= WriteAttempts)
                {
                    logger.LogWarning(
                        conflict,
                        "workloads.parameter_edit: instance={InstanceId} could not clear its stale attachment pin after {Attempts} attempts; nothing written.",
                        instance.Id, attempt);
                    return false;
                }

                if (await workloadInstances.ReloadAsync(instance.Id, cancellationToken).ConfigureAwait(false) is not { } fresh
                    || !SamePin(stalePin, fresh.ReadAttachmentPin().Value))
                {
                    return true;
                }
            }
        }
    }

    private static WorkloadAttachmentPin? NamesOnlyPin(IReadOnlyList<string>? names)
        => names is { Count: > 0 }
            ? new WorkloadAttachmentPin { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = names }
            : null;

    private static bool SamePin(WorkloadAttachmentPin? expected, WorkloadAttachmentPin? actual)
        => expected is not null
            && actual is not null
            && expected.Mode == actual.Mode
            && expected.AttachmentNames.SequenceEqual(actual.AttachmentNames, StringComparer.Ordinal);

    private sealed record JudgedRow(IReadOnlyDictionary<string, string?> Parameters, WorkloadAttachmentPin? Pin)
    {
        public static JudgedRow Of(WorkloadInstance row)
            => new(new Dictionary<string, string?>(row.GetResolvedParameters(), StringComparer.Ordinal), row.ReadAttachmentPin().Value);

        public bool Matches(WorkloadInstance row)
        {
            var parameters = row.GetResolvedParameters();
            var pin = row.ReadAttachmentPin().Value;
            return parameters.Count == Parameters.Count
                && parameters.All(entry => Parameters.TryGetValue(entry.Key, out var judged) && string.Equals(judged, entry.Value, StringComparison.Ordinal))
                && (Pin is null
                    ? pin is null
                    : pin is not null
                        && pin.Mode == Pin.Mode
                        && pin.AttachmentNames.SequenceEqual(Pin.AttachmentNames, StringComparer.Ordinal));
        }
    }

    internal static WorkloadParameterEditGateOutcome Map(WorkloadParameterEditOutcome outcome) => outcome switch
    {
        WorkloadParameterEditOutcome.Success => WorkloadParameterEditGateOutcome.Success,
        WorkloadParameterEditOutcome.NotFound => WorkloadParameterEditGateOutcome.NotFound,
        WorkloadParameterEditOutcome.Conflict => WorkloadParameterEditGateOutcome.Conflict,
        WorkloadParameterEditOutcome.PreconditionFailed => WorkloadParameterEditGateOutcome.PreconditionFailed,
        WorkloadParameterEditOutcome.HostRefused => WorkloadParameterEditGateOutcome.HostRefused,
        _ => WorkloadParameterEditGateOutcome.ValidationFailed,
    };

    internal static bool PathsEqual(WorkloadPrivilegeRequirements before, WorkloadPrivilegeRequirements after)
        => before.DevicePaths.SetEquals(after.DevicePaths)
           && before.DeviceResources.SetEquals(after.DeviceResources)
           && before.DbusPaths.SetEquals(after.DbusPaths)
           && before.HostPaths.SetEquals(after.HostPaths);

    private async Task<RecordedConsent?> ReadConsentAsync(WorkloadInstance instance, CancellationToken cancellationToken)
    {
        if (ApplicationTypeCatalog.IsApplicationTypeId(instance.GroupId))
        {
            var application = await db.WorkloadApplications.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == instance.GroupInstanceId, cancellationToken)
                .ConfigureAwait(false);
            return application is null ? null : new RecordedConsent(application.ConsentedProfile, Grant: null);
        }

        var grant = await consentStore.GetEffectiveGrantAsync(instance.GroupId, cancellationToken).ConfigureAwait(false);
        return grant?.ConsentedProfile is { } profile ? new RecordedConsent(profile, grant) : null;
    }

    private async Task<ConsentRecord> PrepareConsentAsync(
        WorkloadInstance instance,
        RecordedConsent consent,
        WorkloadPrivilegeRequirements after,
        IReadOnlyList<string>? attachmentNames,
        CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, IReadOnlyList<string>>(consent.Profile.AttachmentNames, StringComparer.Ordinal);
        if (attachmentNames is not null)
        {
            names[instance.WorkloadId] = attachmentNames;
        }
        else
        {
            names.Remove(instance.WorkloadId);
        }

        var recorded = consent.Profile.Workloads;
        var workloads = new Dictionary<string, WorkloadPrivilegeRequirements>(recorded, StringComparer.Ordinal)
        {
            [instance.WorkloadId] = after,
        };
        if (consent.Grant is not { } grant)
        {
            return new ApplicationConsentRecord(
                instance.GroupInstanceId, consent.Profile with { Workloads = workloads, AttachmentNames = names });
        }

        var siblingIds = await db.PluginInstances.AsNoTracking()
            .Where(other => other.PluginTypeId == instance.GroupId && other.Id != instance.GroupInstanceId)
            .Select(other => other.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var recordable = await SiblingConsentJoin.RecordableAsync(
                new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [instance.WorkloadId] = after },
                recorded, siblingIds, workloadInstances, requirements, logger, cancellationToken)
            .ConfigureAwait(false);
        workloads[instance.WorkloadId] = recordable[instance.WorkloadId];
        return new PluginConsentRecord(
            grant.RepositoryId, grant.PluginTypeId, consent.Profile with { Workloads = workloads, AttachmentNames = names });
    }

    private async Task<bool> StoreConsentAsync(Guid instanceId, ConsentRecord record, CancellationToken cancellationToken)
    {
        try
        {
            var applied = record switch
            {
                PluginConsentRecord plugin => await consentStore
                    .SetProfileAsync(plugin.SourceId, plugin.PluginTypeId, plugin.Profile, clock.UtcNow, cancellationToken)
                    .ConfigureAwait(false),
                ApplicationConsentRecord application => await ApplyApplicationConsentAsync(application, cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown consent record {record.GetType().Name}."),
            };
            if (!applied)
            {
                LogConsentOwnerGone(logger, instanceId);
                return false;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "workloads.parameter_edit: instance={InstanceId} consent could not be stored; nothing written.",
                instanceId);
            return false;
        }
    }

    private async Task<bool> ApplyApplicationConsentAsync(ApplicationConsentRecord record, CancellationToken cancellationToken)
    {
        var application = await db.WorkloadApplications
            .FirstOrDefaultAsync(candidate => candidate.Id == record.ApplicationId, cancellationToken)
            .ConfigureAwait(false);
        application?.RecordConsent(record.Profile, clock.UtcNow);
        return application is not null;
    }

    private async Task<NetworkGateOutcome> NetworkGateAsync(
        WorkloadManifest manifest,
        WorkloadPrivilegeRequirements after,
        NetworkPostureChange posture,
        bool reaccept,
        CancellationToken cancellationToken)
    {
        if (!reaccept || after.NetworkMode != WorkloadNetworkMode.OperatorNetwork)
        {
            return NetworkGateOutcome.None;
        }

        var names = posture.NewAttachments;
        var enumeration = await networkAttachmentEnumeration.ListAsync(cancellationToken).ConfigureAwait(false);
        var byName = enumeration.Items
            .GroupBy(item => item.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var evaluation = await networkAttachmentEvaluator
            .EvaluateAsync(
                new NetworkAttachmentEvaluationRequest
                {
                    Provider = enumeration.Provider,
                    Mode = WorkloadNetworkMode.OperatorNetwork,
                    Kind = manifest.Kind,
                    Attachments = names.Select(name => Observe(name, byName)).ToList(),
                    EnumerationUnavailableReason = enumeration.UnavailableReason,
                    NodeEligibilitySelector = NodeEligibilitySelector(manifest, posture.NewResolved),
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (evaluation.HasBlockingError)
        {
            var offending = FirstBlockingCheck(evaluation)!;
            return NetworkGateOutcome.Refuse(offending.Message, offending.Id);
        }

        return NetworkGateOutcome.None;
    }

    internal static NetworkAttachmentObservation Observe(
        string name, IReadOnlyDictionary<string, WorkloadNetworkAttachmentDto> byName)
        => new() { Name = name, Exists = byName.ContainsKey(name) };

    private static PreflightCheck? FirstBlockingCheck(NetworkAttachmentEvaluation evaluation)
        => evaluation.Checks.FirstOrDefault(check =>
            !check.Passed
            && check.Severity == PreflightSeverity.Error);

    private static Dictionary<string, string>? NodeEligibilitySelector(
        WorkloadManifest manifest, IReadOnlyDictionary<string, string?> resolved)
    {
        var present = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in manifest.Parameters.Where(p => p.Type == WorkloadParameterType.NodeSelector && !string.IsNullOrEmpty(p.Name)))
        {
            if (resolved.TryGetValue(parameter.Name, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                present[parameter.Name] = raw.Trim();
            }
        }

        return present.Count == 0 ? null : present;
    }

    internal sealed record NetworkPostureChange(
        WorkloadNetworkMode OldMode,
        WorkloadNetworkMode NewMode,
        IReadOnlyList<string> OldAttachments,
        IReadOnlyList<string> NewAttachments,
        IReadOnlyDictionary<string, string?> NewResolved)
    {
        public bool IsChange => OldMode != NewMode || !OldAttachments.SequenceEqual(NewAttachments, StringComparer.Ordinal);

        public static NetworkPostureChange Between(
            WorkloadManifest manifest,
            IReadOnlyDictionary<string, string?> stored,
            IReadOnlyDictionary<string, string?> newValues,
            WorkloadProviderDescriptor provider)
        {
            var oldResolved = WorkloadParameterResolver.Resolve(manifest, stored, provider);
            var newResolved = WorkloadParameterResolver.Resolve(manifest, Merge(stored, newValues), provider);
            return new(
                ModeOf(manifest, oldResolved),
                ModeOf(manifest, newResolved),
                AttachmentsOf(manifest, oldResolved),
                AttachmentsOf(manifest, newResolved),
                newResolved);
        }

        internal static Dictionary<string, string?> Merge(
            IReadOnlyDictionary<string, string?> stored, IReadOnlyDictionary<string, string?> newValues)
        {
            var posted = WorkloadParameterMaskPolicy.RetainMaskedValues(stored, newValues);
            var merged = new Dictionary<string, string?>(stored, StringComparer.Ordinal);
            foreach (var (key, value) in posted)
            {
                merged[key] = value;
            }

            foreach (var key in newValues.Keys.Where(key => !posted.ContainsKey(key)))
            {
                merged.Remove(key);
            }

            return merged;
        }

        private static WorkloadNetworkMode ModeOf(WorkloadManifest manifest, IReadOnlyDictionary<string, string?> resolved)
            => WorkloadPrivilegeRequirements.FromWorkload(
                manifest,
                resolved.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal))
                .NetworkMode;

        private static IReadOnlyList<string> AttachmentsOf(WorkloadManifest manifest, IReadOnlyDictionary<string, string?> resolved)
            => ConsentedAttachmentNames.Applied(manifest, resolved);
    }

    private sealed record NetworkGateOutcome(string? Refusal, string? CheckId)
    {
        public static NetworkGateOutcome None { get; } = new(null, null);

        public static NetworkGateOutcome Refuse(string message, string? checkId) => new(message, checkId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "workloads.parameter_edit: instance={InstanceId} rejected — requires workloads.approve (paths changed: {Paths}; network posture changed: {Network}; beyond recorded consent: {Uncovered})")]
    private static partial void LogParameterEditRejected(ILogger logger, Guid instanceId, bool paths, bool network, bool uncovered);

    [LoggerMessage(Level = LogLevel.Information, Message = "workloads.parameter_edit: instance={InstanceId} was edited by someone else while this edit was judged; nothing written.")]
    private static partial void LogParameterEditRaced(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "workloads.parameter_edit: instance={InstanceId} the grant or application that holds its consent is gone; nothing written.")]
    private static partial void LogConsentOwnerGone(ILogger logger, Guid instanceId);
}
