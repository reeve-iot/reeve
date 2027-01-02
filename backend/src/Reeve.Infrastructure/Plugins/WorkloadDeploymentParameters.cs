using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Plugins;

internal static partial class WorkloadDeploymentParameters
{
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> EffectiveParametersByWorkload(
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> workloadCandidates)
        => workloadCandidates.ToDictionary(entry => entry.Key, entry => entry.Value.Candidate, StringComparer.Ordinal);

    internal static readonly IReadOnlySet<string> NoAppliedWorkloads = new HashSet<string>(StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, string?> EmptyDeploymentParameters =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, string?>? CanonicalDeploymentParameters(
        IReadOnlyDictionary<string, string?>? parameters)
    {
        if (parameters is not { Count: > 0 })
        {
            return null;
        }

        var canonical = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            canonical[name] = value;
        }

        return canonical;
    }

    internal static bool ReservesTheReservedNetworkParameters(Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload)
        => workload.Network is { } net && (net.HostNetwork || net.Attachments.Count > 0);

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedReservedNetworkParameters(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        const string modeKey = Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter;
        const string attachmentsKey =
            Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter;

        var modeOmitted = !submitted.ContainsKey(modeKey);
        var attachmentsOmitted = !submitted.ContainsKey(attachmentsKey);
        if (!modeOmitted && !attachmentsOmitted)
        {
            return submitted;
        }

        var reserving = deployment.Workloads
            .Where(ReservesTheReservedNetworkParameters)
            .Select(w => w.Id)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);
        if (reserving.Count == 0)
        {
            return submitted;
        }

        var pairs = new HashSet<(string? Mode, string? Attachments)>();
        foreach (var (workloadId, stored) in storedByWorkloadId)
        {
            if (!reserving.Contains(workloadId))
            {
                continue;
            }

            var storedMode = NullIfBlank(stored.GetValueOrDefault(modeKey));
            var storedAttachments = NullIfBlank(stored.GetValueOrDefault(attachmentsKey));
            if (storedMode is null && storedAttachments is null)
            {
                continue;
            }

            pairs.Add((storedMode, storedAttachments));
        }

        if (pairs.Count == 0)
        {
            return submitted;
        }

        if (pairs.Count > 1)
        {
            logger.LogWarning(
                "Not re-seeding the reserved network parameters for this update: {PairCount} of the deployment's " +
                "workloads stored DIFFERENT network postures, and the two reserved names are flat across a " +
                "deployment, so no single re-seeded value is right for all of them (fail-closed). The " +
                "submission is applied exactly as it arrived.",
                pairs.Count);
            return submitted;
        }

        var (mode, attachments) = pairs.Single();
        var reseeded = new Dictionary<string, string?>(submitted, StringComparer.Ordinal);
        if (modeOmitted && mode is not null)
        {
            reseeded[modeKey] = mode;
        }

        if (attachmentsOmitted && attachments is not null)
        {
            reseeded[attachmentsKey] = attachments;
        }

        if (reseeded.Count == submitted.Count)
        {
            return submitted;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var keys = string.Join(", ", reseeded.Keys.Except(submitted.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal));
            LogReSeededReservedNetworkParameter(logger, keys);
        }

        return reseeded;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    internal static readonly IReadOnlyList<string> CarriedForwardValueParameters =
    [
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.AppArmorProfileParameterName,
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.RunAsUserParameterName,
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.RunAsGroupParameterName,
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.FsGroupParameterName,
    ];

    internal static readonly IReadOnlyList<string> CarriedForwardFlagParameters =
    [
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.UserNamespaceParameterName,
        Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.ReadOnlyRootFilesystemParameterName,
    ];

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedOperatorParameters(
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        var reseeded = submitted;
        foreach (var key in CarriedForwardValueParameters)
        {
            reseeded = ReseedOmittedValueParameter(key, storedByWorkloadId, reseeded, logger);
        }

        foreach (var key in CarriedForwardFlagParameters)
        {
            reseeded = ReseedOmittedFlagParameter(key, storedByWorkloadId, reseeded, logger);
        }

        return reseeded;
    }

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedValueParameter(
        string key,
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        if (submitted.ContainsKey(key))
        {
            return submitted;
        }

        var values = storedByWorkloadId
            .Select(row => NullIfBlank(row.Stored.GetValueOrDefault(key))?.Trim())
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (values.Count == 0)
        {
            return submitted;
        }

        if (values.Count > 1)
        {
            logger.LogWarning("Not re-seeding {Key}: the deployment's workloads stored different values.", key);
            return submitted;
        }

        LogCarriedForwardParameter(logger, key);
        return new Dictionary<string, string?>(submitted, StringComparer.Ordinal) { [key] = values[0] };
    }

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedFlagParameter(
        string key,
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        if (submitted.ContainsKey(key))
        {
            return submitted;
        }

        var values = storedByWorkloadId
            .Select(row => NullIfBlank(row.Stored.GetValueOrDefault(key)))
            .Where(value => value is not null)
            .Select(value => bool.TryParse(value, out var on) && on)
            .Distinct()
            .ToList();
        if (values.Count == 0 || (values.Count == 1 && !values[0]))
        {
            return submitted;
        }

        if (values.Count > 1)
        {
            logger.LogWarning("Not re-seeding {Key}: the deployment's workloads stored different values.", key);
            return submitted;
        }

        LogCarriedForwardFlag(logger, key);
        return new Dictionary<string, string?>(submitted, StringComparer.Ordinal) { [key] = "true" };
    }

    internal static IReadOnlyDictionary<string, string?> FilterDeploymentParametersForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> allParameters,
        IReadOnlySet<string>? ambiguousExistingClaimKeys = null)
        => Reeve.Workloads.Domain.DesiredSpec.WorkloadDeploymentParameterScope.ForWorkload(
            workload, allParameters, ambiguousExistingClaimKeys);

    internal static IReadOnlyDictionary<string, string?> UnmaskRetainedSecretsForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> stored,
        IReadOnlyDictionary<string, string?> incoming)
    {
        ArgumentNullException.ThrowIfNull(workload);

        return Reeve.Workloads.Core.WorkloadParameterMaskPolicy.RetainMaskedValues(stored, incoming);
    }

    internal static IReadOnlyDictionary<string, string?> PrepareDeploymentParametersForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> submitted,
        IReadOnlyDictionary<string, string?> prior,
        IReadOnlySet<string>? ambiguousExistingClaimKeys = null) =>
        UnmaskRetainedSecretsForWorkload(workload, prior,
            FilterDeploymentParametersForWorkload(workload, submitted,
                ambiguousExistingClaimKeys ?? new HashSet<string>(StringComparer.Ordinal)));

    internal static IReadOnlySet<string> AmbiguousExistingClaimKeys(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment)
        => Reeve.Workloads.Domain.DesiredSpec.WorkloadDeploymentParameterScope.AmbiguousExistingClaimKeys(deployment);

    internal static IReadOnlyDictionary<string, string?> FilterAmbiguousRestoreBindings(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submitted)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(submitted);
        var ambiguousKeys = AmbiguousExistingClaimKeys(deployment);
        if (ambiguousKeys.Count == 0)
            return submitted;

        return submitted.Where(pair => !ambiguousKeys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    internal static async Task<IReadOnlySet<string>> StoreCreationParametersAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService workloadLifecycle,
        Guid pluginInstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submittedParameters,
        CancellationToken cancellationToken)
    {
        var rows = await workloadInstanceRepository
            .ListByPluginInstanceAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);
        var manifestByWorkloadId = ManifestByWorkloadId(deployment);
        var ambiguousExistingClaimKeys = AmbiguousExistingClaimKeys(deployment);
        RefuseAmbiguousRestoreOfACreation(submittedParameters, ambiguousExistingClaimKeys);
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!manifestByWorkloadId.TryGetValue(row.WorkloadId, out var workload))
            {
                continue;
            }

            await workloadLifecycle.SetParametersAsync(
                    row.Id,
                    PrepareDeploymentParametersForWorkload(
                        workload, submittedParameters, row.GetResolvedParameters(), ambiguousExistingClaimKeys),
                    cancellationToken)
                .ConfigureAwait(false);
            stored.Add(row.WorkloadId);
        }

        return stored;
    }

    private static void RefuseAmbiguousRestoreOfACreation(
        IReadOnlyDictionary<string, string?> submittedParameters, IReadOnlySet<string> ambiguousExistingClaimKeys)
    {
        var ambiguous = submittedParameters
            .Where(pair => ambiguousExistingClaimKeys.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (ambiguous.Length > 0)
        {
            throw new Reeve.Workloads.Core.WorkloadParameterValidationException(
                $"The restore in '{string.Join("', '", ambiguous)}' cannot be applied: the volume id is shared by more than one "
                + "workload, so Reeve cannot tell which of them should get the retained volume. Nothing was created. "
                + "Create it without restoring this volume.");
        }
    }

    private static Dictionary<string, Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest> ManifestByWorkloadId(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment) =>
        deployment.Workloads
            .Where(w => !string.IsNullOrEmpty(w.Id))
            .GroupBy(w => w.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private static bool RefusesAmbiguousRestore(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> submittedParameters,
        IReadOnlySet<string> ambiguousExistingClaimKeys,
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance row,
        ILogger logger)
    {
        var refused = workload.Volumes.Any(volume =>
            ambiguousExistingClaimKeys.Contains($"existingClaim.{volume.Id}")
            && submittedParameters.TryGetValue($"existingClaim.{volume.Id}", out var proposed)
            && !string.IsNullOrWhiteSpace(proposed));
        if (refused)
        {
            logger.LogWarning(
                "Refusing the restore (existingClaim) binding for workload '{WorkloadId}' (plugin instance {PluginInstanceId}): its volume id is shared by another workload, so a single existingClaim key cannot be disambiguated (fail-closed). The workload installs WITHOUT restoring.",
                row.WorkloadId, row.GroupInstanceId);
        }

        return refused;
    }

    internal static async Task<IReadOnlySet<string>> ApplyDeploymentParametersAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService workloadLifecycle,
        Guid pluginInstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submittedParameters,
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> candidates,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var successfulWorkloads = new HashSet<string>(StringComparer.Ordinal);

        if (await ReadWorkloadsToApplyAsync(workloadInstanceRepository, pluginInstanceId, deployment, logger).ConfigureAwait(false)
            is not var (rows, manifestByWorkloadId))
        {
            return successfulWorkloads;
        }

        var application = new ParameterApplication(
            workloadInstanceRepository, workloadLifecycle, pluginInstanceId, deployment, submittedParameters, candidates, logger);
        foreach (var row in rows)
        {
            if (manifestByWorkloadId.TryGetValue(row.WorkloadId, out var workload)
                && await ApplyToWorkloadAsync(application, row, workload).ConfigureAwait(false))
            {
                successfulWorkloads.Add(row.WorkloadId);
            }
        }
        return successfulWorkloads;
    }

    private static async Task<(IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> Rows,
        Dictionary<string, Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest> ManifestByWorkloadId)?> ReadWorkloadsToApplyAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Guid pluginInstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        ILogger logger)
    {
        try
        {
            var rows = await workloadInstanceRepository
                .ListByPluginInstanceAsync(pluginInstanceId, CancellationToken.None)
                .ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return null;
            }

            return (rows, ManifestByWorkloadId(deployment));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Reading/filtering deployment workloads for plugin instance {PluginInstanceId} failed (best-effort) — the install already committed; workloads stay PendingConfiguration and can be reconfigured later.",
                pluginInstanceId);
            return null;
        }
    }

    private static async Task<bool> ApplyToWorkloadAsync(
        ParameterApplication application,
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance row,
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload)
    {
        var (_, _, _, deployment, submittedParameters, candidates, logger) = application;
        var candidate = candidates.GetValueOrDefault(row.WorkloadId);
        var ambiguousExistingClaimKeys = AmbiguousExistingClaimKeys(deployment);
        var workloadAmbiguous = RefusesAmbiguousRestore(
            workload, submittedParameters, ambiguousExistingClaimKeys, row, logger);

        if (candidate is null)
        {
            logger.LogWarning("No prevalidated parameter candidate exists for workload instance {WorkloadInstanceId}; refusing the post-commit parameter write.", row.Id);
            return false;
        }
        IReadOnlyDictionary<string, string?> forWorkload = PrepareDeploymentParametersForWorkload(
            workload, submittedParameters, row.GetResolvedParameters(), ambiguousExistingClaimKeys);

        var hasRestoreBinding = forWorkload.Any(kv =>
            kv.Key.StartsWith("existingClaim.", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(kv.Value));

        var setParametersSucceeded = await TrySetWorkloadParametersAsync(
            application, row, workload, ambiguousExistingClaimKeys, hasRestoreBinding).ConfigureAwait(false);

        if (workloadAmbiguous && setParametersSucceeded)
        {
            await StampAmbiguousRestoreRefusedNoteAsync(application.WorkloadInstanceRepository, row.Id, logger).ConfigureAwait(false);
        }

        return setParametersSucceeded;
    }

    private static async Task<bool> TrySetWorkloadParametersAsync(
        ParameterApplication application,
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance row,
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlySet<string> ambiguousExistingClaimKeys,
        bool hasRestoreBinding)
    {
        var (workloadInstanceRepository, workloadLifecycle, pluginInstanceId, _, submittedParameters, _, logger) = application;
        try
        {
            await SetParametersRetryingLostRaceAsync(workloadInstanceRepository, workloadLifecycle, row.Id,
                fresh => PrepareDeploymentParametersForWorkload(workload, submittedParameters, fresh.GetResolvedParameters(), ambiguousExistingClaimKeys)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            if (hasRestoreBinding)
            {
                logger.LogError(ex,
                    "RESTORE-binding (existingClaim) failed for workload instance {WorkloadInstanceId} (workload '{WorkloadId}', plugin instance {PluginInstanceId}) — parking it PendingConfiguration (NOT deploying a fresh empty PVC; the operator chose to restore). Re-supply the restore, or install without restoring.",
                    row.Id, row.WorkloadId, pluginInstanceId);
                await ParkWorkloadForFailedRestoreAsync(workloadInstanceRepository, row.Id, ex, logger).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning(ex,
                    "Applying install-time deployment parameters to workload instance {WorkloadInstanceId} (workload '{WorkloadId}', plugin instance {PluginInstanceId}) failed (best-effort) — unresolved required values remain configurable, while optional-only workloads continue with defaults.",
                    row.Id, row.WorkloadId, pluginInstanceId);
            }

            return false;
        }
    }

    private sealed record ParameterApplication(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository WorkloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService WorkloadLifecycle,
        Guid PluginInstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest Deployment,
        IReadOnlyDictionary<string, string?> SubmittedParameters,
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> Candidates,
        ILogger Logger);

    private static Task<bool> SetParametersRetryingLostRaceAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService workloadLifecycle,
        Guid workloadInstanceId,
        Func<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance, IReadOnlyDictionary<string, string?>> parametersForRow)
        => Reeve.Infrastructure.Workloads.WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstanceRepository,
            [workloadInstanceId],
            async () =>
            {
                var fresh = await workloadInstanceRepository.GetByIdAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Workload instance {workloadInstanceId} disappeared before parameters could be applied.");
                await workloadLifecycle.SetParametersAsync(workloadInstanceId, parametersForRow(fresh), CancellationToken.None).ConfigureAwait(false);
                return true;
            },
            CancellationToken.None);

    private static async Task ParkWorkloadForFailedRestoreAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Guid workloadInstanceId,
        Exception cause,
        ILogger logger)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;

            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    var persisted = await workloadInstanceRepository
                        .TrySetRestoreBindingUnresolvedAsync(workloadInstanceId, now, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (persisted)
                    {
                        break;
                    }

                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    logger.LogWarning(ex,
                        "Attempt {Attempt}/{MaxAttempts} to durably persist the RestoreBindingUnresolved hold for workload " +
                        "instance {WorkloadInstanceId} faulted transiently — retrying.",
                        attempt, maxAttempts, workloadInstanceId);
                }
            }

            try
            {
                var row = await workloadInstanceRepository.ReloadAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false);
                if (row is null)
                {
                    return;
                }

                var message = $"Restore (existingClaim) could not be applied: {cause.Message} — the instance is held and " +
                    "will NOT deploy a fresh empty volume. Uninstall and reinstall to restore (or install without restoring); " +
                    "a restore binding cannot be re-supplied.";
                if (message.Length > Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.MaxStateMessageLength)
                {
                    message = message[..Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.MaxStateMessageLength];
                }

                row.SetRestoreBindingUnresolved(true, now);

                if (row.State == Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration
                    || Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceStateMachine.IsValidTransition(
                        row.State, Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration))
                {
                    row.TransitionTo(
                        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration,
                        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadStateReason.ConfigRequired,
                        message,
                        now);
                }

                await workloadInstanceRepository.UpdateAsync(row, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not stamp the cosmetic ConfigRequired reason on workload instance {WorkloadInstanceId} after a " +
                    "failed restore (best-effort) — the durable RestoreBindingUnresolved flag is already persisted.",
                    workloadInstanceId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not park workload instance {WorkloadInstanceId} for a failed restore (best-effort) — the durable RestoreBindingUnresolved flag is the intended hold.",
                workloadInstanceId);
        }
    }

    private static async Task StampAmbiguousRestoreRefusedNoteAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Guid workloadInstanceId,
        ILogger logger)
    {
        try
        {
            var row = await workloadInstanceRepository.GetByIdAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false);
            if (row is null)
            {
                return;
            }

            const string note = "Restore (existingClaim) was refused: this volume id is shared by more than one " +
                "workload, so a single restore binding cannot be disambiguated — the workload installed WITHOUT " +
                "restoring (fresh volume).";

            row.TransitionTo(row.State, row.StateReason, note, DateTimeOffset.UtcNow);
            await workloadInstanceRepository.UpdateAsync(row, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not surface the ambiguous-restore refusal on workload instance {WorkloadInstanceId} (best-effort) — the refusal is still logged.",
                workloadInstanceId);
        }
    }

    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> PriorParametersByWorkload(
        IEnumerable<(string WorkloadId, IReadOnlyDictionary<string, string?> Parameters)> rows) =>
        rows.GroupBy(row => row.WorkloadId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyDictionary<string, string?>)group.SelectMany(row => row.Parameters)
                    .GroupBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(parameter => parameter.Key,
                        parameter => parameter.Select(pair => pair.Value).Distinct(StringComparer.Ordinal).Take(2).ToArray() is { Length: 1 } values
                            ? values[0]
                            : null,
                        StringComparer.Ordinal),
                StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-seeded the reserved network parameter(s) {Keys} of this update from the instance's stored resolved parameters — the submission omitted them, and re-resolving them from the author declaration would have moved the workload off the network the operator chose.")]
    private static partial void LogReSeededReservedNetworkParameter(ILogger logger, string keys);

    [LoggerMessage(Level = LogLevel.Information, Message = "Carried forward {Key} from the instance's stored resolved parameters.")]
    private static partial void LogCarriedForwardParameter(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Carried forward {Key}=true from the instance's stored resolved parameters.")]
    private static partial void LogCarriedForwardFlag(ILogger logger, string key);
}
