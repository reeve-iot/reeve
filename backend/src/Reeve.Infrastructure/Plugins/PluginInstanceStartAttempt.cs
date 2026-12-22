using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceStartAttempt(
    PluginInstanceManager owner, Guid instanceId, PluginInstanceManager.InstanceLane lane, PluginInstanceManager.LaneOperation op)
{
    private readonly CancellationToken cancellationToken = op.StartToken;
    private string? priorFaultMessage;
    private StandingFault priorFault;
    private InstanceRecord? priorFaultRecord;

    private string pluginTypeId = "";
    private InfrastructureDeviceEventSink? eventSink;
    private IReevePlugin? plugin;
    private IPluginFactory? factory;
    private IPluginHostServices? createdHostServices;
    private IPluginHostServices? hostServices;
    private IReevePlugin? starting;
    private bool started;
    private bool inPluginCode;
    private string? loadedVersion;
    private long startedOnRevision;
    private long startedOnReadSeq;
    private PluginConfig? builtOn;

    private string assemblyPath = "";

    private PluginInstanceConfig startConfig = null!;
    private IReadOnlyDictionary<string, string> config = new Dictionary<string, string>();
    private PluginManifestPermissions builtInRequested = PluginManifestPermissions.Empty;
    private IReadOnlyCollection<PluginConfigField> configSchema = [];
    private Guid systemUserId;
    private Guid repositoryId;
    private PluginManifestPermissions requestedPermissions = PluginManifestPermissions.Empty;
    private bool provisional;

    private ILogger Logger => owner.Logger;

    internal async Task<PluginInstanceManager.CallExit> RunAsync()
    {
        if (owner.RunningPlugins.ContainsKey(instanceId))
        {
            Logger.LogWarning("Plugin instance {InstanceId} is already running.", instanceId);
            return new PluginInstanceManager.CallExit(new CallResult.Ok(owner.RunningVersionOf(instanceId)), null);
        }

        try
        {
            return await StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await FailAsync(ex).ConfigureAwait(false);
        }
    }

    private async Task<PluginInstanceManager.CallExit> StartAsync()
    {
        if (await ReadRowAsync().ConfigureAwait(false) is { } rowExit)
            return rowExit;
        if (RefuseUnstartable() is { } unstartable)
            return unstartable;
        if (LeftToSupervisor() is { } supervised)
            return supervised;
        if (ResolveFactory() is { } unresolved)
            return unresolved;
        if (factory is PooledPluginFactory && owner.SupervisorHolds)
            return LeftToSupervisorExit();

        owner.RuntimeRecords.SetStartingVersion(instanceId, pluginTypeId, loadedVersion);

        await VerifyDeclaredTypeAsync().ConfigureAwait(false);
        await ReadConfigAsync().ConfigureAwait(false);

        var issueRegistry = owner.CreateIssueRegistry(instanceId, pluginTypeId);
        if (await RefuseUnreadableSecretsAsync(issueRegistry).ConfigureAwait(false) is { } unreadable)
            return unreadable;

        await ResolvePermissionsAsync().ConfigureAwait(false);

        using var ingestViewScope = owner.ScopeFactory.CreateScope();
        var ingestViewCache = ingestViewScope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();
        await CreateAndStartPluginAsync(ingestViewCache, issueRegistry).ConfigureAwait(false);
        await owner.WorkloadIngestion.ActivateAsync(instanceId).ConfigureAwait(false);
        await ClearSecretUnreadableIssueAsync(issueRegistry).ConfigureAwait(false);
        Publish();
        await HashAssemblyAsync().ConfigureAwait(false);

        return new PluginInstanceManager.CallExit(new CallResult.Ok(loadedVersion), null);
    }

    private PluginInstanceManager.CallExit? LeftToSupervisor() =>
        owner.SupervisorHolds && owner.Registry.FindRegistered(pluginTypeId)?.Factory is PooledPluginFactory
            ? LeftToSupervisorExit()
            : null;

    private PluginInstanceManager.CallExit LeftToSupervisorExit()
    {
        owner.EnsurePooledInstances();
        return new PluginInstanceManager.CallExit(new CallResult.NotApplicable(), null);
    }

    private async Task<PluginInstanceManager.CallExit?> ReadRowAsync()
    {
        lock (lane.Gate)
        {
            if (!op.MayStart)
                return PluginInstanceManager.CallExit.Abandon();
            op.ReadSeq = startedOnReadSeq = owner.NextReadSequence();
        }
        builtOn = owner.GenerationGuard.BeginBuild();
        var pluginInstance = await owner.InstanceRows.LoadForStartAsync(instanceId, builtOn, cancellationToken).ConfigureAwait(false);
        if (!op.MayStart)
            return PluginInstanceManager.CallExit.Abandon();
        if (owner.FaultedPlugins.TryRemove(instanceId, out priorFault))
        {
            priorFaultMessage = priorFault.ErrorMessage;
            priorFaultRecord = owner.RuntimeRecords.Get(instanceId);
        }
        if (pluginInstance is null)
        {
            return await RefuseRowAsync(rowPluginTypeId: null, NotStartedReason.RowGone).ConfigureAwait(false);
        }

        pluginTypeId = pluginInstance.Value.PluginTypeId;
        startedOnRevision = pluginInstance.Value.ConfigRevision;
        lock (lane.Gate)
            op.ReadRevision = startedOnRevision;
        if (!pluginInstance.Value.IsEnabled)
        {
            return await RefuseRowAsync(pluginTypeId, NotStartedReason.RowDisabled).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<PluginInstanceManager.CallExit> RefuseRowAsync(string? rowPluginTypeId, NotStartedReason reason)
    {
        owner.SecretWaits.Clear(instanceId);
        lock (lane.Gate)
            op.Detached = owner.Detach(instanceId);
        var detached = op.TakeDetached();
        await owner.StopCoreAsync(instanceId, detached, op.StopToken).ConfigureAwait(false);
        if (reason == NotStartedReason.RowGone)
        {
            owner.RuntimeRecords.Remove(instanceId);
        }

        PluginInstanceManager.LogPluginInstanceNotStartedRow(
            Logger,
            instanceId,
            rowPluginTypeId ?? "unknown",
            reason == NotStartedReason.RowGone ? "gone" : "disabled");
        return new PluginInstanceManager.CallExit(new CallResult.NotStarted(reason), null);
    }

    private PluginInstanceManager.CallExit? RefuseUnstartable()
    {
        if (owner.Registry.IsInstanceless(pluginTypeId) && owner.Registry.FindRegistered(pluginTypeId) is null)
        {
            return SkipInstanceless();
        }

        if (owner.AbandonedCalls.IsPending(instanceId))
        {
            Logger.LogWarning("Plugin instance {InstanceId} ({PluginTypeId}) NOT started: {Reason}",
                instanceId, pluginTypeId, PluginInstanceManager.PreviousCopyStillRunning);
            if (priorFaultMessage is not null)
                owner.FaultedPlugins[instanceId] = priorFault;
            return owner.Faulted(instanceId, pluginTypeId, recordVersion: null, occurrenceVersion: null, PluginInstanceManager.PreviousCopyStillRunning);
        }

        owner.RuntimeRecords.SetStarting(instanceId, pluginTypeId);

        return PluginReleaseManifest.IsReservedPluginTypeId(pluginTypeId) ? RefuseReservedType() : null;
    }

    private PluginInstanceManager.CallExit RefuseReservedType()
    {
        var reservedLevel = owner.RecoveryBackoff.IsNewRefusal(instanceId, "reserved_plugin_type_id") ? LogLevel.Error : LogLevel.Debug;
        if (Logger.IsEnabled(reservedLevel))
        {
            Logger.Log(reservedLevel,
                "Plugin instance {InstanceId} NOT started: its plugin type '{PluginTypeId}' is reserved "
                + "(an api/plugins route segment or the platform's own plugin type id). Uninstall it and "
                + "re-install the plugin under a different plugin type id.",
                instanceId, pluginTypeId);
        }

        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, "reserved_plugin_type_id");
        return owner.Faulted(instanceId, pluginTypeId, recordVersion: null, occurrenceVersion: null, "reserved_plugin_type_id");
    }

    private PluginInstanceManager.CallExit SkipInstanceless()
    {
        PluginInstanceManager.LogSkippedRegistrationOnlyType(Logger, instanceId, pluginTypeId);
        owner.RuntimeRecords.Remove(instanceId);
        return new PluginInstanceManager.CallExit(new CallResult.NotApplicable(), null);
    }

    private PluginInstanceManager.CallExit? ResolveFactory()
    {
        if (owner.Registry.FindRegistered(pluginTypeId) is { } registered)
        {
            factory = registered.Factory;
            loadedVersion = registered.Version;
            assemblyPath = factory is PooledPluginFactory { Build: PluginBuildRef.InDirectory build } ? build.EntryPath : "";
            return null;
        }

        if (owner.Registry.RefusalOf(pluginTypeId) is not { } refusal)
            throw new InvalidOperationException(owner.NotLoadedText(pluginTypeId));

        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, refusal.Problem);
        if (refusal.UpgradeHostCures)
            owner.MarkHostUpgradeRequired(instanceId, refusal.Problem);
        return owner.Faulted(
            instanceId, pluginTypeId, refusal.Version, refusal.Version, refusal.Problem,
            occurrenceReason: Catalogue.NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem),
            repeatsOnBoot: true, upgradeHostCures: refusal.UpgradeHostCures);
    }

    private async Task VerifyDeclaredTypeAsync()
    {
        inPluginCode = true;
        var declaredPluginTypeId = factory!.PluginTypeId;
        inPluginCode = false;
        if (string.Equals(declaredPluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            return;

        if (owner.RecoveryBackoff.IsNewRefusal(instanceId, $"identity_mismatch: {declaredPluginTypeId}"))
        {
            using var auditScope = owner.ScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(new AuditEntry(
                null,
                "plugin.load.identity_mismatch",
                PluginInstanceManager.PluginInstanceEntityType,
                instanceId,
                new
                {
                    instanceId,
                    expectedPluginTypeId = pluginTypeId,
                    actualPluginTypeId = declaredPluginTypeId,
                    assemblyPath,
                }), cancellationToken);
        }

        inPluginCode = true;
        throw new InvalidOperationException(
            $"Plugin assembly '{assemblyPath}' declares plugin type '{declaredPluginTypeId}' but instance {instanceId} expects '{pluginTypeId}'. Refusing to start.");
    }

    private async Task ReadConfigAsync()
    {
        inPluginCode = true;
        var sensitiveFields = factory!.ConfigurationSchema
            .Where(field => field.Sensitive)
            .Select(field => field.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        inPluginCode = false;

        startConfig = await new PluginInstanceConfigReader(owner, instanceId, pluginTypeId)
            .ReadAsync(factory, sensitiveFields, cancellationToken).ConfigureAwait(false);
        config = startConfig.Config;
    }

    private async Task<PluginInstanceManager.CallExit?> RefuseUnreadableSecretsAsync(PluginIssueRegistry issueRegistry)
    {
        if (await PluginInstanceStartInputs.RefuseUnreadableSecretsAsync(instanceId, startConfig.Read.UnreadableFields, issueRegistry, cancellationToken).ConfigureAwait(false) is not { } reason)
            return null;

        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, reason);
        return owner.Faulted(instanceId, pluginTypeId, recordVersion: loadedVersion, occurrenceVersion: loadedVersion, reason);
    }

    private async Task ResolvePermissionsAsync()
    {
        inPluginCode = true;
        builtInRequested = PluginRequestedPermissionsResolver.WithoutInstallation(factory!);
        configSchema = factory!.ConfigurationSchema;
        inPluginCode = false;

        systemUserId = await owner.SystemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
        (repositoryId, requestedPermissions, provisional) = await owner.ResolveRequestedAsync(
            builtInRequested, pluginTypeId, logFailure: true, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task CreateAndStartPluginAsync(DeviceIngestViewCache ingestViewCache, PluginIssueRegistry issueRegistry)
    {
        eventSink = owner.CreateEventSink(instanceId, pluginTypeId, ingestViewCache);

        hostServices = createdHostServices = await PluginInstanceStartInputs.CreateHostServicesAsync(
            owner, instanceId, pluginTypeId, repositoryId, requestedPermissions, systemUserId, eventSink, issueRegistry, builtOn, config, configSchema, cancellationToken).ConfigureAwait(false);

        inPluginCode = true;
        plugin = factory!.Create(instanceId, config, hostServices);

        var startingPlugin = starting = plugin;
        await owner.LifecycleCalls.CallAsync(instanceId, nameof(IReevePlugin.StartAsync), owner.LifecycleCalls.Deadline(),
            token => startingPlugin.StartAsync(token), cancellationToken).ConfigureAwait(false);
        started = true;
        inPluginCode = false;
    }

    private Task ClearSecretUnreadableIssueAsync(PluginIssueRegistry issueRegistry) =>
        PluginInstanceStartInputs.ClearUnreadableSecretsIssueAsync(instanceId, issueRegistry, Logger);

    private void Publish()
    {
        var requested = builtInRequested;
        var manager = owner;
        var typeId = pluginTypeId;
        var snapshot = PluginGrantSnapshot.Of(hostServices!) is { } grantSnapshot
            ? PluginInstanceManager.WithProvisionalResolver(
                grantSnapshot, provisional,
                async ct => await manager.ResolveRequestedAsync(requested, typeId, logFailure: false, cancellationToken: ct).ConfigureAwait(false))
            : null;
        var entry = (plugin!, eventSink!, pluginTypeId, assemblyPath, factory!, hostServices!, owner.NextIncarnation());
        if (!owner.TryPublish(instanceId, lane, op, entry, hostServices!.GrantedPermissions, snapshot,
                new RunningInstanceRevision(instanceId, startedOnReadSeq, startedOnRevision), builtOn))
        {
            op.CancelStart();
            throw new OperationCanceledException(op.StartToken);
        }
        plugin = null;
        eventSink = null;
        createdHostServices = null;
        owner.NoteStarted(instanceId);
        owner.RuntimeRecords.SetFinal(instanceId, pluginTypeId, loadedVersion, InstanceStatus.Running);
        PluginInstanceManager.LogPluginInstanceStartedInPlace(Logger, instanceId, pluginTypeId);
        _ = owner.RequestSessionResyncAsync(instanceId);
    }

    private async Task HashAssemblyAsync()
    {
        if (string.IsNullOrEmpty(assemblyPath))
            return;

        try
        {
            var sha = await owner.HashAssemblyAsync(assemblyPath);
            owner.LoadedAssemblyShas[assemblyPath] = sha;
            PluginInstanceManager.LogAssemblyHashed(Logger, assemblyPath, sha);
        }
        catch (Exception shaEx)
        {
            Logger.LogWarning(shaEx, "Could not compute SHA-256 for assembly {AssemblyPath}. SHA tracking will be populated after the next reload.", assemblyPath);
        }
    }

    private async Task<PluginInstanceManager.CallExit> FailAsync(Exception ex)
    {
        var abandonedStart = (ex as PluginLifecycleOverrunException)?.Abandoned;
        await ReleaseUnpublishedAsync(abandonedStart).ConfigureAwait(false);

        if (owner.IsCallerCancellation(ex, cancellationToken)
            || (abandonedStart is not null && (cancellationToken.IsCancellationRequested || owner.IsStopping)))
        {
            return Cancelled();
        }

        return Failed(ex);
    }

    private async Task ReleaseUnpublishedAsync(Task? abandonedStart)
    {
        var calls = owner.LifecycleCalls;
        if (started && plugin is not null)
        {
            await calls.StopAndDisposeUnpublishedAsync(instanceId, plugin, op.StopToken).ConfigureAwait(false);
            plugin = null;
        }
        if (abandonedStart is not null && plugin is not null)
        {
            calls.DisposeOnceCallEnds(abandonedStart, plugin, instanceId, stopAfterLateStart: true);
            plugin = null;
        }
        await calls.DisposePluginQuietlyAsync(plugin, instanceId, calls.Deadline()).ConfigureAwait(false);
        if (createdHostServices is IAsyncDisposable hostServicesDisposable)
            await calls.DisposeQuietlyAsync(hostServicesDisposable, instanceId).ConfigureAwait(false);
        await calls.DisposeQuietlyAsync(eventSink, instanceId).ConfigureAwait(false);
        await owner.WorkloadIngestion.RetireAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
    }

    private PluginInstanceManager.CallExit Cancelled()
    {
        PluginInstanceManager.LogStartPluginInstanceCancelled(Logger, instanceId, pluginTypeId);
        if (priorFaultRecord is { } before)
        {
            owner.FaultedPlugins[instanceId] = priorFault;
            owner.RuntimeRecords.SetFinal(instanceId, before.PluginTypeId, before.Version, before.Status);
        }
        else if (!string.IsNullOrEmpty(pluginTypeId))
        {
            owner.RuntimeRecords.SetFinal(instanceId, pluginTypeId, loadedVersion, InstanceStatus.Stopped);
        }

        return PluginInstanceManager.CallExit.Abandon();
    }

    private PluginInstanceManager.CallExit Failed(Exception ex)
    {
        var refusal = PluginInstanceManager.StartRefusalOf(ex);
        var failure = refusal.Failure;
        var callFailure = ex as Pools.Pooled.PooledPluginCallException;
        var awayPoolId = callFailure?.AwayPoolId;
        var firstOfStretch = !Pools.Pooled.PooledCallFailures.WaitsForPool(ex) || owner.RecoveryBackoff.ReportNoPool(instanceId);
        var startFailureLevel = StartFailureLevel(firstOfStretch, awayPoolId, Pools.Pooled.PooledCallFailures.MetUnplacedType(ex));
        LogStartFailure(startFailureLevel, ex, awayPoolId);

        if (!string.IsNullOrEmpty(pluginTypeId) && startFailureLevel == LogLevel.Error)
            owner.Metrics.RecordPluginError(pluginTypeId, ex.GetType().Name);
        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, failure, awayPoolId);

        var occurrenceVersion = inPluginCode && !Pools.Pooled.PooledCallFailures.CarriesNoVersion(ex) ? loadedVersion : null;
        if (string.IsNullOrEmpty(pluginTypeId))
            return new PluginInstanceManager.CallExit(new CallResult.Failed(failure, null), ExceptionDispatchInfo.Capture(ex));

        var faulted = owner.Faulted(
            instanceId, pluginTypeId, loadedVersion, occurrenceVersion, failure, refusal.Occurrence,
            repeatsOnBoot: callFailure?.IsVerificationVerdict == true,
            awayPoolId: awayPoolId, unsettledPoolId: callFailure?.UnsettledPoolId,
            occurrenceAlreadyRecorded: !firstOfStretch && awayPoolId is not null);
        return faulted with { Failure = ExceptionDispatchInfo.Capture(ex) };
    }

    private static LogLevel StartFailureLevel(bool firstOfStretch, string? awayPoolId, bool unplaced)
    {
        if (!firstOfStretch)
            return LogLevel.Debug;
        return awayPoolId is null && !unplaced ? LogLevel.Error : LogLevel.Information;
    }

    private void LogStartFailure(LogLevel startFailureLevel, Exception ex, string? awayPoolId)
    {
        if (startFailureLevel == LogLevel.Information && awayPoolId is null)
            PluginInstanceManager.LogStartWaitsForPlacement(Logger, instanceId, pluginTypeId);
        else if (startFailureLevel == LogLevel.Information)
            PluginInstanceManager.LogStartWaitsForPool(Logger, instanceId, pluginTypeId, awayPoolId!, (ex as Pools.Pooled.PooledPluginCallException)?.Absence!);
        else
            Logger.Log(startFailureLevel, ex, "Failed to start plugin instance {InstanceId} ({PluginTypeId}).", instanceId, pluginTypeId);
    }
}
