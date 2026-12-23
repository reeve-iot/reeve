using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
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
    PluginInstallWorkloadGates workloadGates)
{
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
        var request = attempt.Request;
        var willApplyParameters = request.DeploymentParameters is { Count: > 0 };
        var materializeParameters = willApplyParameters
            ? WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, request.DeploymentParameters!)
            : null;
        var materialized = await TryMaterializeAsync(targetInstance.Id, materializeParameters, willApplyParameters);

        if (!willApplyParameters || !materialized)
            return;

        var appliedWorkloads = await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            workloadInstanceRepository, lifecycle, targetInstance.Id, deployment,
            request.DeploymentParameters!, attempt.WorkloadCandidates, logger, CancellationToken.None);
        var auditedChanges = attempt.WorkloadBindingChanges.Where(change => appliedWorkloads.Contains(change.WorkloadId)).ToArray();
        await workloadGates.AuditWorkloadBindingChangesAsync(attempt.ActorUserId, targetInstance.Id, auditedChanges, CancellationToken.None);
    }

    private async Task<bool> TryMaterializeAsync(
        Guid instanceId, IReadOnlyDictionary<string, string?>? materializeParameters, bool willApplyParameters)
    {
        try
        {
            var materializeOutcome = consentEnforcer is null
                ? (WorkloadConsentMaterializeOutcome?)null
                : (await consentEnforcer.MaterializeAsync(
                    instanceId,
                    materializeParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters,
                    suppressReconcileNudge: willApplyParameters,
                    CancellationToken.None)).Outcome;
            if (materializeOutcome == WorkloadConsentMaterializeOutcome.Held && willApplyParameters)
            {
                logger.LogWarning(
                    "A provider switch became pending while plugin instance {InstanceId} was being installed, so its workloads were not materialized and the restore bindings were not applied; the retained volumes stay retained and can be re-attached once the switch completes.",
                    instanceId);
            }

            return materializeOutcome == WorkloadConsentMaterializeOutcome.Materialized;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Materializing deployment workloads for installed plugin instance {InstanceId} failed (best-effort); the consent enforcer will converge them.",
                instanceId);
            return false;
        }
    }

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
