using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Workloads.Consent;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallActivation(
    IAuditWriter auditWriter,
    IPluginInstanceManager pluginInstanceManager,
    IPluginTypeView pluginTypes,
    PluginRegistry registry,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    ILogger<PluginRepositoryService> logger,
    IWorkloadConsentEnforcer? consentEnforcer,
    Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle,
    PluginInstallWorkloadGates workloadGates,
    IWorkloadWriteTransaction workloadWrites,
    Reeve.Workloads.Abstractions.IWorkloadReconcileNudge reconcileNudge)
{
    public async Task CommitAsync(
        PluginInstallAttempt attempt, Func<CancellationToken, Task> commit, CancellationToken cancellationToken)
    {
        if (FirstContainersWithValues(attempt) is not { } first)
        {
            await commit(cancellationToken);
            return;
        }

        try
        {
            attempt.StoredContainerValues = await workloadWrites.RunAsync(
                async () =>
                {
                    await commit(cancellationToken);
                    return await CreateWithValuesAsync(attempt, first, cancellationToken);
                },
                _ => true,
                cancellationToken);
        }
        catch (PluginInstallFailedException refused) when (refused.Reason == PluginRepositoryService.WorkloadUpdateRefusedReason)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = refused.Reason }), CancellationToken.None);
            throw;
        }
        catch (Reeve.Workloads.Core.WorkloadParameterValidationException invalid)
        {
            const string reason = PluginRepositoryService.WorkloadParameterValueInvalidReason;
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason }),
                CancellationToken.None);
            throw new PluginInstallFailedException(reason, invalid.Message, invalid);
        }
    }

    private FirstContainers? FirstContainersWithValues(PluginInstallAttempt attempt) =>
        attempt is
        {
            TargetInstance: { } instance, TargetHasWorkloads: false, Manifest.Deployment: { } deployment,
            Request.DeploymentParameters: { Count: > 0 } values,
        }
        && consentEnforcer is not null && workloadLifecycle is not null
            ? new FirstContainers(instance.Id, deployment, values, consentEnforcer, workloadLifecycle)
            : null;

    private async Task<IReadOnlySet<string>> CreateWithValuesAsync(
        PluginInstallAttempt attempt, FirstContainers first, CancellationToken cancellationToken)
    {
        var materialized = await first.Enforcer.MaterializeAsync(
            first.InstanceId, WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(first.Deployment, first.Values),
            suppressReconcileNudge: true, cancellationToken);
        if (materialized.Outcome != WorkloadConsentMaterializeOutcome.Materialized)
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.WorkloadUpdateRefusedReason,
                $"'{attempt.Manifest.PluginTypeId}' {attempt.Release.Version} was not installed: its containers could not be "
                + $"created, so the deployment values cannot be stored ({materialized.Message ?? "no reason was given"}). "
                + "Remove the cause and install the version again.");
        }

        return await WorkloadDeploymentParameters.StoreCreationParametersAsync(
            workloadInstanceRepository, first.Lifecycle, first.InstanceId, first.Deployment, first.Values, cancellationToken);
    }

    public async Task<NativePluginRefusal?> ActivateAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (attempt.TargetInstance is { } targetInstance && workloadLifecycle is not null && attempt.Manifest.Deployment is { } deployment)
            await MaterializeAsync(attempt, targetInstance, deployment, workloadLifecycle);

        await EnforceModuleConsentAsync(attempt);

        return await RegisterAsync(attempt, cancellationToken);
    }

    private async Task MaterializeAsync(
        PluginInstallAttempt attempt, PluginInstance targetInstance,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService lifecycle)
    {
        var applied = attempt.StoredContainerValues
            ?? await TryMaterializeAsync(attempt, targetInstance.Id, deployment, lifecycle);
        if (applied is null)
            return;

        await reconcileNudge.NudgeAllAsync("plugin-first-containers", CancellationToken.None);
        var auditedChanges = attempt.WorkloadBindingChanges.Where(change => applied.Contains(change.WorkloadId)).ToArray();
        await workloadGates.AuditWorkloadBindingChangesAsync(attempt.ActorUserId, targetInstance.Id, auditedChanges, CancellationToken.None);
    }

    private async Task<IReadOnlySet<string>?> TryMaterializeAsync(
        PluginInstallAttempt attempt, Guid instanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService lifecycle)
    {
        if (consentEnforcer is null)
            return null;

        try
        {
            return await workloadWrites.RunAsync(
                () => MaterializeAndApplyAsync(consentEnforcer, attempt, instanceId, deployment, lifecycle),
                _ => true,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Materializing the deployment workloads of installed plugin instance {InstanceId} failed. Containers that exist keep the values they have; missing ones, for which no values were given, are created by the consent enforcer.",
                instanceId);
            return null;
        }
    }

    private async Task<IReadOnlySet<string>?> MaterializeAndApplyAsync(
        IWorkloadConsentEnforcer enforcer, PluginInstallAttempt attempt, Guid instanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService lifecycle)
    {
        var submitted = attempt.Request.DeploymentParameters is { Count: > 0 } values ? values : null;
        var materializeParameters = submitted is null
            ? WorkloadDeploymentParameters.EmptyDeploymentParameters
            : WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, submitted);
        var outcome = (await enforcer.MaterializeAsync(
            instanceId, materializeParameters, suppressReconcileNudge: true, CancellationToken.None)).Outcome;
        if (outcome != WorkloadConsentMaterializeOutcome.Materialized)
        {
            if (outcome == WorkloadConsentMaterializeOutcome.Held && submitted is not null)
            {
                logger.LogWarning(
                    "A provider switch became pending while plugin instance {InstanceId} was being installed, so the values given with the install were not applied; its containers keep the values they have, and retained volumes stay retained.",
                    instanceId);
            }

            return null;
        }

        return submitted is null
            ? WorkloadDeploymentParameters.NoAppliedWorkloads
            : await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
                workloadInstanceRepository, lifecycle, instanceId, deployment,
                submitted, attempt.WorkloadCandidates, logger, CancellationToken.None);
    }

    private sealed record FirstContainers(
        Guid InstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest Deployment,
        IReadOnlyDictionary<string, string?> Values,
        IWorkloadConsentEnforcer Enforcer,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService Lifecycle);

    private async Task EnforceModuleConsentAsync(PluginInstallAttempt attempt)
    {
        if (attempt.Manifest.Deployment is null || consentEnforcer is null)
            return;

        try
        {
            await consentEnforcer.EnforceModuleAsync(attempt.Manifest.PluginTypeId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Enforcing consent for plugin type '{PluginTypeId}' after install failed (best-effort).",
                attempt.Manifest.PluginTypeId);
        }
    }

    private async Task<NativePluginRefusal?> RegisterAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var pluginTypeId = attempt.Manifest.PluginTypeId;
        try
        {
            await pluginTypes.RefreshAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(exception,
                "The plugin type '{PluginTypeId}' {Version} is installed, but this replica could not read the installed types; the next refresh loads it.",
                pluginTypeId, attempt.Release.Version);
            return null;
        }

        var refusal = registry.RefusalOf(pluginTypeId);
        foreach (var instanceId in attempt.TypeInstances.Select(instance => instance.Id)
            .Union(pluginInstanceManager.GetRunningInstanceIds(pluginTypeId)))
        {
            Mark(instanceId, refusal);
        }

        if (refusal is { UpgradeHostCures: true })
        {
            await auditWriter.WriteAsync(
                new AuditEntry(attempt.ActorUserId, "plugin.load.rejected", "PluginType", null, new { pluginTypeId, reason = refusal.Code }),
                cancellationToken);
        }

        return refusal;
    }

    private void Mark(Guid instanceId, NativePluginRefusal? refusal)
    {
        if (refusal is null)
            pluginInstanceManager.ClearRemedy(instanceId);
        else if (refusal.UpgradeHostCures)
            pluginInstanceManager.MarkHostUpgradeRequired(instanceId, refusal.Problem);
        else
            pluginInstanceManager.MarkArtifactRejected(instanceId, refusal.Problem);
    }
}
