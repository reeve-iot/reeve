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
    IDeploymentCapabilities capabilities) : IWorkloadParameterEditGate
{
    internal const int WriteAttempts = 3;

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

        var instance = await workloadInstances.GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return new(WorkloadParameterEditGateOutcome.NotFound);
        }

        var judged = JudgedRow.Of(instance);

        var inputsRead = await inputsProvider.GetInputsAsync(instance, cancellationToken).ConfigureAwait(false);
        if (inputsRead.Refusal is { } hostRefusal)
        {
            return new(WorkloadParameterEditGateOutcome.HostRefused, Error: hostRefusal);
        }

        if (inputsRead.Inputs is not { } inputs)
        {
            return new(WorkloadParameterEditGateOutcome.NotFound);
        }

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
                    return new(WorkloadParameterEditGateOutcome.PermissionDenied,
                        Error: "A user is required to bind or unbind a workload secret reference.");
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
            return new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: ex.Message);
        }

        if (await activeIntents.GetActiveIntentIdAsync(instance.GroupInstanceId, cancellationToken).ConfigureAwait(false) is { } intentId)
        {
            return new(WorkloadParameterEditGateOutcome.Conflict, intentId);
        }

        var read = await requirements.ForParameterEditAsync(instance.Id, newValues, cancellationToken).ConfigureAwait(false);
        if (read.Status == WorkloadRequirementsStatus.NotFound)
        {
            return new(WorkloadParameterEditGateOutcome.NotFound);
        }

        if (read.Status == WorkloadRequirementsStatus.HostRefused)
        {
            return new(WorkloadParameterEditGateOutcome.HostRefused, Error: read.Message);
        }

        if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } facts }
            || !facts.After.TryGetValue(instance.WorkloadId, out var after))
        {
            return new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: read.Message ?? "The parameter edit cannot be resolved.");
        }

        var manifest = inputs.WorkloadManifest;
        var before = facts.Before?.GetValueOrDefault(instance.WorkloadId);
        var posture = NetworkPostureChange.Between(manifest, instance.GetResolvedParameters(), newValues, inputs.EffectiveProvider);
        var grant = await consentStore.GetEffectiveGrantAsync(instance.GroupId, cancellationToken).ConfigureAwait(false);
        WorkloadPrivilegeRequirements? consented = null;
        grant?.ConsentedProfile?.Workloads.TryGetValue(instance.WorkloadId, out consented);

        var consentedNames = grant?.ConsentedProfile?.AttachmentNames.GetValueOrDefault(instance.WorkloadId);
        var drift = !posture.IsChange && posture.NewMode == WorkloadNetworkMode.OperatorNetwork
            ? await driftReader
                .ReadAsync(instance, NamesOnlyPin(consentedNames), inputs.EffectiveProvider.Id, cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (drift is not null)
        {
            return new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: drift.Explanation);
        }

        var reaccept = posture.IsChange;

        var pathsChanged = before is null || !PathsEqual(before, after);
        var uncovered = consented is null || !consented.Covers(after, out _);
        var needsApproval = pathsChanged || reaccept || (uncovered && grant?.ConsentedProfile is not null);
        if (needsApproval && PrivilegedWideningJudge.Widens(after))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, caller, "Consenting to a privileged workload edit is refused.");
        }

        if (needsApproval && !await approveAuthorized().ConfigureAwait(false))
        {
            LogParameterEditRejected(logger, instance.Id, pathsChanged, posture.IsChange, uncovered);
            return new(WorkloadParameterEditGateOutcome.ApprovalRequired);
        }

        var network = await NetworkGateAsync(manifest, after, posture, reaccept, cancellationToken)
            .ConfigureAwait(false);
        if (network.Refusal is { } refusal)
        {
            logger.LogWarning(
                "workloads.parameter_edit: instance={InstanceId} REFUSED by the day-2 network gate (checkId={CheckId}); nothing persisted.",
                instance.Id, network.CheckId);
            return new(WorkloadParameterEditGateOutcome.ValidationFailed, Error: refusal);
        }

        var pinnedNames = reaccept ? posture.NewAttachments : consentedNames;
        var pins = after.NetworkMode == WorkloadNetworkMode.OperatorNetwork && pinnedNames is { Count: > 0 }
            ? await attachmentPins
                .PinsAsync(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [instance.WorkloadId] = pinnedNames }, cancellationToken)
                .ConfigureAwait(false)
            : new Dictionary<string, WorkloadAttachmentPin>(StringComparer.Ordinal);

        var precondition = new WorkloadWritePrecondition { RequirementsFingerprint = facts.Fingerprint, AttachmentPins = pins };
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
                    return new(WorkloadParameterEditGateOutcome.ConcurrentWrite);
                }

                if (await workloadInstances.ReloadAsync(instance.Id, cancellationToken).ConfigureAwait(false) is not { } fresh)
                {
                    return new(WorkloadParameterEditGateOutcome.NotFound);
                }

                if (!judged.Matches(fresh))
                {
                    LogParameterEditRaced(logger, instance.Id);
                    return new(
                        WorkloadParameterEditGateOutcome.PreconditionFailed,
                        Error: "The workload was changed by someone else while the edit was applied; nothing was written. Reload and try again.");
                }

                instance = fresh;
            }
        }

        if (written.Outcome != WorkloadParameterEditOutcome.Success)
        {
            return new(Map(written.Outcome), written.ActiveIntentId, written.Error);
        }

        await AuditSecretBindingChangesAsync(actorUserId, instance.GroupInstanceId, instance.WorkloadId,
            bindingChanges, cancellationToken).ConfigureAwait(false);

        if (reaccept && pins.Count == 0 && instance.ReadAttachmentPin().Value is not null)
        {
            await ClearPinAsync(instance, cancellationToken).ConfigureAwait(false);
        }

        if (needsApproval && grant?.ConsentedProfile is not null)
        {
            await RecordProfileAsync(
                    instance, grant, after, ConsentedAttachmentNames.Of(after, posture.NewResolved), cancellationToken)
                .ConfigureAwait(false);
        }

        return new(WorkloadParameterEditGateOutcome.Success);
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

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }

    private async Task ClearPinAsync(WorkloadInstance instance, CancellationToken cancellationToken)
    {
        var stalePin = instance.ReadAttachmentPin().Value;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await lifecycle.PinAttachmentAsync(instance.Id, null, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (WorkloadConcurrencyConflictException conflict)
            {
                if (attempt >= WriteAttempts)
                {
                    logger.LogError(
                        conflict,
                        "workloads.parameter_edit: instance={InstanceId} was written, but its stale attachment pin could not be cleared after {Attempts} attempts.",
                        instance.Id, attempt);
                    return;
                }

                if (await workloadInstances.ReloadAsync(instance.Id, cancellationToken).ConfigureAwait(false) is not { } fresh
                    || !SamePin(stalePin, fresh.ReadAttachmentPin().Value))
                {
                    return;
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
           && before.DbusPaths.SetEquals(after.DbusPaths)
           && before.HostPaths.SetEquals(after.HostPaths);

    private async Task RecordProfileAsync(
        WorkloadInstance instance,
        Reeve.Domain.Entities.PluginGrant grant,
        WorkloadPrivilegeRequirements after,
        IReadOnlyList<string>? attachmentNames,
        CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, IReadOnlyList<string>>(grant.ConsentedProfile!.AttachmentNames, StringComparer.Ordinal);
        if (attachmentNames is not null)
        {
            names[instance.WorkloadId] = attachmentNames;
        }
        else
        {
            names.Remove(instance.WorkloadId);
        }

        try
        {
            var recorded = grant.ConsentedProfile!.Workloads;
            var typeKey = instance.GroupId.Trim().ToLowerInvariant();
            var siblingIds = await db.PluginInstances.AsNoTracking()
                .Where(other => other.PluginTypeId.Trim().ToLower() == typeKey && other.Id != instance.GroupInstanceId)
                .Select(other => other.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var recordable = await SiblingConsentJoin.RecordableAsync(
                    new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { [instance.WorkloadId] = after },
                    recorded, siblingIds, workloadInstances, requirements, logger, cancellationToken)
                .ConfigureAwait(false);
            var workloads = new Dictionary<string, WorkloadPrivilegeRequirements>(recorded, StringComparer.Ordinal)
            {
                [instance.WorkloadId] = recordable[instance.WorkloadId],
            };
            await consentStore.SetProfileAsync(
                    grant.RepositoryId, grant.PluginTypeId,
                    grant.ConsentedProfile with { Workloads = workloads, AttachmentNames = names }, clock.UtcNow, cancellationToken)
                .ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "workloads.parameter_edit: instance={InstanceId} was written, but its consent was not recorded; enforcement holds what consent does not cover.",
                instance.Id);
        }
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
                AttachmentsOf(oldResolved),
                AttachmentsOf(newResolved),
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

        private static IReadOnlyList<string> AttachmentsOf(IReadOnlyDictionary<string, string?> resolved)
            => WorkloadNetworkAttachmentGrammar.SplitNames(
                resolved.GetValueOrDefault(WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter));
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
}
