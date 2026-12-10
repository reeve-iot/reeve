using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Consent;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginInstallActivation(
    IAuditWriter auditWriter,
    IPluginInstanceManager pluginInstanceManager,
    IWasmHotInstaller wasmHotInstaller,
    INativePluginTypeRegistrar nativePluginTypeRegistrar,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    ILogger<PluginRepositoryService> logger,
    IWorkloadConsentEnforcer? consentEnforcer,
    Runtime.PluginRuntimeRecords runtimeRecords,
    Reeve.Application.Bootstrap.ISafeModeState safeModeState,
    Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle,
    PluginInstallWorkloadGates workloadGates)
{
    public async Task<NativeHotLoadResult> ActivateAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (attempt.TargetInstance is { } targetInstance && workloadLifecycle is not null && attempt.Manifest.Deployment is { } deployment)
            await MaterializeAsync(attempt, targetInstance, deployment, workloadLifecycle);

        await EnforceModuleConsentAsync(attempt);

        return attempt.IsWasm
            ? await HotLoadWasmAsync(attempt, cancellationToken)
            : await HotLoadNativeAsync(attempt, cancellationToken);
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

    private async Task<NativeHotLoadResult> HotLoadWasmAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        WasmHotActivation? activation = null;
        string? hostFailure = null;
        try
        {
            activation = await wasmHotInstaller.RegisterAndActivateFromDirectoryAsync(attempt.TargetDir, attempt.Release.Version, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            hostFailure = "the activation was cancelled";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin install: WASM hot-registration failed for {PluginTypeId}; a restart is required.",
                attempt.Manifest.PluginTypeId);
            hostFailure = ex.Message;
        }

        return PluginHotActivation.JudgeWasmInstall(
            pluginInstanceManager, attempt.TargetInstance?.Id, attempt.Release.Version, activation, hostFailure,
            stopping: runtimeRecords.IsStopping, logger);
    }

    private async Task<NativeHotLoadResult> HotLoadNativeAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var pluginTypeId = attempt.Manifest.PluginTypeId;
        var (registration, preparedParts) = await RegisterNativeAsync(attempt, cancellationToken);

        if (registration is { Result: Runtime.CallResult.Ok })
            await wasmHotInstaller.MigrateSensitiveConfigurationBestEffortAsync(
                pluginTypeId, cancellationToken);

        var typeInstances = attempt.TypeInstances;
        return await PluginHotActivation.HotLoadNativeInstancesAsync(
            pluginInstanceManager, typeInstances.Select(p => p.Id), typeInstances.Where(p => p.IsEnabled).Select(p => p.Id),
            pluginTypeId, attempt.Release.Version, registration, logger, cancellationToken,
            inSafeMode: safeModeState.IsActive, stopping: runtimeRecords.IsStopping,
            afterLoads: preparedParts is null
                ? null
                : loads => NativeActivationTail.AfterAsync(preparedParts, loads, cancellationToken));
    }

    private async Task<(Runtime.ActivationCall? Registration, NativeRegisterOutcome? PreparedParts)> RegisterNativeAsync(
        PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var pluginTypeId = attempt.Manifest.PluginTypeId;
        Runtime.ActivationCall? registration = null;
        NativeRegisterOutcome? preparedParts = null;
        var registrationSubject = new Runtime.FaultSubject.Registration(pluginTypeId);
        try
        {
            var nativeRegistration = await nativePluginTypeRegistrar.RegisterFromDirectoryAsync(attempt.TargetDir, attempt.Release.Version, cancellationToken);
            registration = nativeRegistration?.Call;
            preparedParts = nativeRegistration is { SwapsParts: true } ? nativeRegistration : null;
            if (nativeRegistration is not ({ Registered: true } or { Instanceless: true, SwapsParts: true }))
                await ReportUnregisteredAsync(attempt, nativeRegistration, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogNativeHotRegistrationCancelled(logger, pluginTypeId);
            registration = new Runtime.ActivationCall(Runtime.CallKind.Registration, registrationSubject, new Runtime.CallResult.Cancelled());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin install: hot-registering native type '{PluginTypeId}' threw (best-effort); the install itself succeeded and the type will appear after the next backend restart.",
                pluginTypeId);
            registration = new Runtime.ActivationCall(
                Runtime.CallKind.Registration, registrationSubject, new Runtime.CallResult.Failed(ex.Message, null));
        }

        return (registration, preparedParts);
    }

    private async Task ReportUnregisteredAsync(
        PluginInstallAttempt attempt, NativeRegisterOutcome? nativeRegistration, CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Plugin install: native type '{PluginTypeId}' was not hot-registered ({Reason}); it will not appear in the plugin-type catalogue until the backend restarts.",
            attempt.Manifest.PluginTypeId, nativeRegistration?.DeclineReason ?? "no_outcome");
        if (nativeRegistration is { UpgradeHostCures: true })
            await auditWriter.WriteAsync(new AuditEntry(attempt.ActorUserId, "plugin.load.rejected", "PluginType",
                null, new { pluginTypeId = attempt.Manifest.PluginTypeId, reason = nativeRegistration.DeclineReason }),
                cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: hot-registering native type '{PluginTypeId}' was cancelled; the type will appear after the next backend restart.")]
    private static partial void LogNativeHotRegistrationCancelled(ILogger logger, string pluginTypeId);
}
