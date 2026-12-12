using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Plugins;

public interface IWasmHotInstaller
{
    Task<WasmHotActivation> RegisterAndActivateFromDirectoryAsync(string installDir, string version, CancellationToken ct);

    ValueTask MigrateSensitiveConfigurationBestEffortAsync(string pluginTypeId, CancellationToken ct);

    Task<IReadOnlyList<PluginConfigHostFault>> ConfigHostFaultsAsync(string modulePath, IReadOnlyCollection<string> manifestHosts, CancellationToken ct);
}

public sealed record WasmHotActivation(WasmRegisterOutcome Registration, ActivationOutcome Outcome);

public interface IPluginArtifactRePull
{
    Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken);
}

internal sealed partial class WasmHotInstaller(
    IWasmRegistrar registrar,
    IPluginInstanceManager pluginInstanceManager,
    IAutomationTriggerReloader automationTriggerReloader,
    IEnabledPluginInstanceIds enabledInstanceIds,
    IPluginArtifactRePull rePull,
    INativePluginTypeRegistrar nativeTypeRegistrar,
    PluginRegistry pluginRegistry,
    IServiceScopeFactory scopeFactory,
    IPluginRollFenceCheck fenceCheck,
    ILogger<WasmHotInstaller> logger,
    PluginRuntimeRecords runtimeRecords) : IWasmHotInstaller, IPluginInstallActivator
{
    private static readonly HashSet<string> ArtifactJudgements = new(StringComparer.Ordinal)
    {
        "sha256_mismatch", "invalid_module", "invalid_artifact", "invalid_assembly", "entrypoint_missing",
        "asset_too_large", "invalid_manifest", PluginRepositoryService.InstalledDigestChangedReason,
    };

    public Task<IReadOnlyList<PluginConfigHostFault>> ConfigHostFaultsAsync(
        string modulePath, IReadOnlyCollection<string> manifestHosts, CancellationToken ct) =>
        registrar.ConfigHostFaultsAsync(modulePath, manifestHosts, ct);

    private bool IsStopping => runtimeRecords.IsStopping;

    private bool InSafeMode => runtimeRecords.SafeMode != SafeModeCause.Off;

    public async Task<WasmHotActivation> RegisterAndActivateFromDirectoryAsync(
        string installDir, string version, CancellationToken ct)
    {
        var manifest = InstalledPluginManifest.TryRead(installDir)
            ?? throw new InvalidOperationException(
                $"on-disk manifest missing or invalid at '{installDir}'.");
        return await RegisterAndActivateWithOutcomeAsync(manifest, version, ct).ConfigureAwait(false);
    }

    internal async Task<WasmHotActivation> RegisterAndActivateWithOutcomeAsync(
        InstalledPluginManifest manifest, string version, CancellationToken ct)
    {
        var calls = new List<ActivationCall>();
        var (registration, hostFailure) = await ActivateAsync(manifest, version, calls, ct).ConfigureAwait(false);
        return new WasmHotActivation(registration, ActivationOutcome.Ran(version, calls, hostFailure, IsStopping));
    }

    public Task<ActivationOutcome> EnsureLocalAndActivateAsync(PluginInstallEvent installEvent, CancellationToken cancellationToken) =>
        EnsureLocalAndActivateAsync(installEvent, RegistryCommits.Immediate, cancellationToken);

    public async Task<ActivationOutcome> EnsureLocalAndActivateAsync(
        PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken)
    {
        var target = installEvent.Version;
        if (!Guid.TryParse(installEvent.RepositoryId, out var repositoryId))
        {
            logger.LogWarning(
                "Plugin hot-install broadcast: ignoring event with unparseable repositoryId '{RepositoryId}'.",
                installEvent.RepositoryId);
            return ActivationOutcome.NotRun(target, DidNotRunReason.NotReady, "unparseable repository id");
        }

        string dir;
        try
        {
            dir = await rePull
                .EnsureArtifactPresentAsync(repositoryId, target, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            return ActivationOutcome.Ran(target, [], "cancelled before the artifact was present", IsStopping);
        }
        catch (Reeve.Application.Plugins.PluginInstallFailedException ex) when (JudgesArtifact(ex.Reason))
        {
            var subject = new FaultSubject.Registration(installEvent.PluginTypeId);
            var reason = $"{ex.Reason}: {ex.Message}";
            runtimeRecords.RecordOccurrence(installEvent.PluginTypeId, subject, target, reason);
            return ActivationOutcome.Ran(
                target, [new ActivationCall(CallKind.Registration, subject, new CallResult.Failed(reason, target))], null, IsStopping);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin hot-install broadcast: the artifact of '{PluginTypeId}' {Version} is not present here; nothing was activated.",
                installEvent.PluginTypeId, target);
            return ActivationOutcome.NotRun(target, DidNotRunReason.NotReady, ex.Message);
        }

        var manifest = InstalledPluginManifest.TryRead(dir);
        if (manifest is null)
        {
            logger.LogWarning(
                "Plugin hot-install broadcast: on-disk manifest missing/invalid at '{Dir}' for '{PluginTypeId}'; skipping activation.",
                dir, installEvent.PluginTypeId);
            return ActivationOutcome.NotRun(target, DidNotRunReason.NotReady, "on-disk manifest missing or invalid");
        }

        var calls = new List<ActivationCall>();
        string? hostFailure;

        if (manifest.LoaderKind == PluginLoaderKind.Native)
        {
            return await ActivateNativeTypeAsync(manifest, dir, target, commit, calls, cancellationToken).ConfigureAwait(false);
        }

        (_, hostFailure) = await ActivateAsync(manifest, target, calls, commit, cancellationToken).ConfigureAwait(false);
        return ActivationOutcome.Ran(target, calls, hostFailure, IsStopping);
    }

    private async Task<ActivationOutcome> ActivateNativeTypeAsync(
        InstalledPluginManifest manifest, string dir, string target, RegistryCommit commit, List<ActivationCall> calls, CancellationToken cancellationToken)
    {
        string? hostFailure;
        NativeRegisterOutcome? prepared = null;
        try
        {
            var registration = await nativeTypeRegistrar.RegisterFromDirectoryAsync(dir, target, commit, cancellationToken).ConfigureAwait(false);
            calls.Add(registration.Call);
            prepared = registration;
            if (registration.UpgradeHostCures)
            {
                using var auditScope = scopeFactory.CreateScope();
                await auditScope.ServiceProvider.GetRequiredService<Reeve.Application.Auditing.IAuditWriter>()
                    .WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "plugin.load.rejected", "PluginType",
                        null, new { pluginTypeId = manifest.PluginTypeId, reason = registration.DeclineReason }), cancellationToken);
            }
            if (registration.Result is CallResult.Cancelled or CallResult.Failed)
                return ActivationOutcome.Ran(target, calls, null, IsStopping);
            if (registration.Registered)
                await MigrateSensitiveConfigurationBestEffortAsync(manifest.PluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            return ActivationOutcome.Ran(target, calls, "cancelled during the type registration", IsStopping);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Native hot-install broadcast: hot-registering type '{PluginTypeId}' on this replica threw; continuing to the instance reload.",
                manifest.PluginTypeId);
            calls.Add(new ActivationCall(
                CallKind.Registration, new FaultSubject.Registration(manifest.PluginTypeId), new CallResult.Failed(ex.Message, null)));
        }

        hostFailure = await ActivateNativeInstancesAsync(manifest.PluginTypeId, target, calls, cancellationToken).ConfigureAwait(false);
        if (prepared is { SwapsParts: true })
            calls[0] = (await prepared.AfterInstanceCallsAsync(calls, commit, hostFailure, cancellationToken).ConfigureAwait(false)).Call;
        return ActivationOutcome.Ran(target, calls, hostFailure, IsStopping);
    
    }

    private static bool JudgesArtifact(string reason) =>
        ArtifactJudgements.Contains(reason)
        || (reason.StartsWith("signature_", StringComparison.Ordinal)
            && PluginSignatureVerifier.JudgesArtifact(reason["signature_".Length..]));

    private bool IsCallerCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && (ct.IsCancellationRequested || IsStopping);

    private async Task<string?> ActivateNativeInstancesAsync(
        string pluginTypeId, string target, List<ActivationCall> calls, CancellationToken cancellationToken)
    {
        var runningIds = pluginInstanceManager.GetRunningInstanceIds(pluginTypeId);
        string? hostFailure = null;

        List<Guid> notRunning;
        try
        {
            notRunning = (await enabledInstanceIds.ReadAsync(pluginTypeId, cancellationToken).ConfigureAwait(false))
                .Except(runningIds)
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Native hot-install broadcast: could not read the enabled instances of '{PluginTypeId}'; starting none of them now.",
                pluginTypeId);
            hostFailure = $"the enabled instances could not be read: {ex.Message}";
            notRunning = [];
        }

        if (InSafeMode)
        {
            calls.AddRange(runningIds.Select(id => new ActivationCall(
                CallKind.Reload, new FaultSubject.Instance(id), new CallResult.SkippedSafeMode())));
            calls.AddRange(notRunning.Select(id => new ActivationCall(
                CallKind.Start, new FaultSubject.Instance(id), new CallResult.SkippedSafeMode())));
            return hostFailure;
        }

        foreach (var instanceId in runningIds)
        {
            var result = await pluginInstanceManager.ReloadPluginInstanceWithResultAsync(instanceId, cancellationToken).ConfigureAwait(false);
            calls.Add(new ActivationCall(CallKind.Reload, new FaultSubject.Instance(instanceId), result));
        }

        var reloadedOntoTarget = 0;
        foreach (var instanceId in notRunning)
        {
            var answer = await StartAtTargetAsync(pluginTypeId, instanceId, target, cancellationToken).ConfigureAwait(false);
            calls.Add(answer.Call);
            if (answer.ReloadedOntoTarget)
                reloadedOntoTarget++;
        }

        LogHotInstallInstancesActivated(
            logger,
            runningIds.Count + reloadedOntoTarget,
            notRunning.Count - reloadedOntoTarget,
            pluginTypeId);
        return hostFailure;
    }

    private Task<ActivationStartAnswer> StartAtTargetAsync(
        string pluginTypeId, Guid instanceId, string? target, CancellationToken cancellationToken) =>
        ActivationStart.StartAtTargetAsync(
            pluginInstanceManager, instanceId, pluginTypeId, target,
            ct => InstallationRecordNamesAsync(pluginTypeId, target!, ct), logger, cancellationToken);

    private async Task<bool> InstallationRecordNamesAsync(string pluginTypeId, string version, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<IPluginInstallationRecords>()
                .ReadAllAsync(cancellationToken).ConfigureAwait(false);
            return string.Equals(
                Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(rows, pluginTypeId)?.InstalledVersion?.Trim(),
                version.Trim(), StringComparison.Ordinal);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex,
                "Plugin activation: the installation record of '{PluginTypeId}' could not be read, so no instance is reloaded onto {TargetVersion} now.",
                pluginTypeId, version);
            return false;
        }
    }

    public async Task<WasmRegisterOutcome> RegisterAndActivateAsync(
        InstalledPluginManifest manifest, string? version, CancellationToken ct) =>
        (await ActivateAsync(manifest, version, [], ct).ConfigureAwait(false)).Registration;

    public async ValueTask MigrateSensitiveConfigurationBestEffortAsync(string pluginTypeId, CancellationToken ct)
    {
        var factory = pluginRegistry.Find(pluginTypeId);
        if (factory is not null)
            await PluginSensitiveConfigMigrationPass.RunFactoryBestEffortAsync(factory, scopeFactory, logger, ct)
                .ConfigureAwait(false);
    }

    internal Task<(WasmRegisterOutcome Registration, string? HostFailure)> ActivateAsync(
        InstalledPluginManifest manifest, string? version, List<ActivationCall> calls, CancellationToken ct) =>
        ActivateAsync(manifest, version, calls, RegistryCommits.Immediate, ct);

    internal async Task<(WasmRegisterOutcome Registration, string? HostFailure)> ActivateAsync(
        InstalledPluginManifest manifest, string? version, List<ActivationCall> calls, RegistryCommit commit, CancellationToken ct)
    {
        try
        {
            await fenceCheck.CheckBeforeFenceAsync(ct).ConfigureAwait(false);
        }
        catch (PluginRollTurnRefusedException ex)
        {
            logger.LogWarning("WASM hot-install did not register '{PluginTypeId}': {Reason}.", manifest.PluginTypeId, ex.Message);
            var refused = new WasmRegisterOutcome(false, WasmPluginKind.Unknown, manifest.PluginTypeId, ex.Message)
            {
                Result = new CallResult.Refused(ex.Kind),
            };
            calls.Add(refused.Call);
            return (refused, null);
        }

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, version, commit, ct).ConfigureAwait(false);
        calls.Add(outcome.Call);
        if (!outcome.Registered)
        {
            if (outcome.Result is not CallResult.Cancelled)
                logger.LogWarning(
                    "WASM hot-install declined registration for '{PluginTypeId}': {Reason}",
                    outcome.PluginTypeId, outcome.DeclineReason);
            return (outcome, null);
        }

        await MigrateSensitiveConfigurationBestEffortAsync(outcome.PluginTypeId, ct).ConfigureAwait(false);

        string? hostFailure = null;
        switch (outcome.Kind)
        {
            case WasmPluginKind.NotificationSink:
            case WasmPluginKind.HttpEndpoint:
                hostFailure = await ActivateFactoryKindAsync(outcome.PluginTypeId, version, calls, ct).ConfigureAwait(false);
                break;

            case WasmPluginKind.Trigger:
                automationTriggerReloader.RequestTypeRestartHere(outcome.PluginTypeId);
                break;

            case WasmPluginKind.Block:
                break;

            default:
                logger.LogWarning(
                    "WASM hot-install: unhandled kind {Kind} for '{PluginTypeId}'; registered but not activated.",
                    outcome.Kind, outcome.PluginTypeId);
                break;
        }

        return (outcome, hostFailure);
    }

    private async Task<string?> ActivateFactoryKindAsync(string pluginTypeId, string? target, List<ActivationCall> calls, CancellationToken ct)
    {
        var runningIds = pluginInstanceManager.GetRunningInstanceIds(pluginTypeId).ToList();
        IReadOnlyList<Guid> enabledIds;
        try
        {
            enabledIds = await enabledInstanceIds.ReadAsync(pluginTypeId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "WASM hot-install: could not read the enabled instances of '{PluginTypeId}'.", pluginTypeId);
            return $"the enabled instances could not be read: {ex.Message}";
        }

        if (InSafeMode)
        {
            calls.AddRange(enabledIds.Select(id => new ActivationCall(
                CallKind.Start, new FaultSubject.Instance(id), new CallResult.SkippedSafeMode())));
            return null;
        }

        IAsyncDisposable swap;
        try
        {
            swap = await pluginInstanceManager
                .BeginSwapAsync(runningIds.Union(enabledIds).ToList(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "WASM hot-install: the swap bracket for '{PluginTypeId}' could not be taken.", pluginTypeId);
            return $"the swap bracket could not be taken: {ex.Message}";
        }

        string? hostFailure = null;
        try
        {
            foreach (var runningId in runningIds)
            {
                var result = await pluginInstanceManager.StopInstanceWithResultAsync(runningId, ct).ConfigureAwait(false);
                calls.Add(new ActivationCall(CallKind.Stop, new FaultSubject.Instance(runningId), result));
            }

            foreach (var instanceId in enabledIds)
            {
                if (fenceCheck.StoppingInsideTurn)
                {
                    calls.Add(new ActivationCall(
                        CallKind.Start, new FaultSubject.Instance(instanceId), new CallResult.Refused(RefusalKind.Stopping)));
                    continue;
                }

                calls.Add((await StartAtTargetAsync(pluginTypeId, instanceId, target, ct).ConfigureAwait(false)).Call);
            }
        }
        finally
        {
            try
            {
                await swap.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "WASM hot-install: lifting the swap bracket for '{PluginTypeId}' threw.", pluginTypeId);
                hostFailure = $"the swap bracket could not be lifted: {ex.Message}";
            }
        }

        return hostFailure;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Native hot-install broadcast: reloaded {Reloaded} and started {Started} instance(s) of '{PluginTypeId}' on this replica.")]
    private static partial void LogHotInstallInstancesActivated(ILogger logger, int reloaded, int started, string pluginTypeId);
}
