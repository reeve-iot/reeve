using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceStartAttempt(
    PluginInstanceManager owner, Guid instanceId, PluginInstanceManager.InstanceLane lane, PluginInstanceManager.LaneOperation op)
{
    private const string PinUnreadable = "the installed version could not be read; the newest version on disk was used";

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
    private string? compatibilityWarning;
    private long startedOnRevision;
    private long startedOnReadSeq;
    private Reeve.Cluster.IGeneration? builtOn;

    private PluginAssemblyPathSelection resolved = new PluginAssemblyPathSelection.Missing(false);
    private string assemblyPath = "";
    private string? pin;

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
        if (await ResolveFactoryAsync().ConfigureAwait(false) is { } unresolved)
            return unresolved;
        if (SkipNotPoolHost() is { } hostedElsewhere)
            return hostedElsewhere;

        owner.RuntimeRecords.SetStartingVersion(instanceId, pluginTypeId, loadedVersion);

        await VerifyDeclaredTypeAsync().ConfigureAwait(false);
        await ReadConfigAsync().ConfigureAwait(false);

        var issueRegistry = owner.CreateIssueRegistry(instanceId, pluginTypeId);
        if (await RefuseUnreadableSecretsAsync(issueRegistry).ConfigureAwait(false) is { } unreadable)
            return unreadable;

        await ResolvePermissionsAsync().ConfigureAwait(false);
        if (RefuseMissingRequiredFields() is { } missing)
            return missing;

        using var ingestViewScope = owner.ScopeFactory.CreateScope();
        var ingestViewCache = ingestViewScope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();
        await CreateAndStartPluginAsync(ingestViewCache, issueRegistry).ConfigureAwait(false);
        await owner.WorkloadIngestion.ActivateAsync(instanceId).ConfigureAwait(false);
        await ClearSecretUnreadableIssueAsync(issueRegistry).ConfigureAwait(false);
        Publish();
        await HashAssemblyAsync().ConfigureAwait(false);

        return new PluginInstanceManager.CallExit(new CallResult.Ok(loadedVersion), null);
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

    private PluginInstanceManager.CallExit? SkipNotPoolHost()
    {
        if (factory is not Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactory pooled)
            return null;
        if (pooled.AssignedPool is not { } poolId || !owner.PoolHostRule.Holds(poolId))
            return null;

        owner.SecretWaits.Clear(instanceId);
        owner.ClearRemedy(instanceId);
        owner.RecoveryBackoff.Reset(instanceId);
        owner.RuntimeRecords.Remove(instanceId);
        PluginInstanceManager.LogSkippedNotPoolHost(Logger, instanceId, pluginTypeId, poolId);
        return new PluginInstanceManager.CallExit(new CallResult.NotStarted(NotStartedReason.NotPoolHost), null);
    }

    private async Task<PluginInstanceManager.CallExit?> ResolveFactoryAsync()
    {
        resolved = owner.ResolveAssemblyPathAndPin(pluginTypeId);
        if (resolved is PluginAssemblyPathSelection.Refused frameworkRefusal)
        {
            return await RefuseEntryAsync(frameworkRefusal).ConfigureAwait(false);
        }
        TakeSelectedEntry();

        compatibilityWarning = PluginInstanceManager.UnmetFloorWarning(resolved as PluginAssemblyPathSelection.Resolved);
        var refusal = string.IsNullOrEmpty(assemblyPath)
            ? SelectRegisteredFactory(owner.Registry.FindRegistered(pluginTypeId))
            : SelectNativeFactory();
        if (refusal is not null)
            return refusal;

        if (factory == null)
        {
            if (owner.Registry.IsInstanceless(pluginTypeId))
            {
                return SkipInstanceless();
            }

            throw new InvalidOperationException(owner.NotLoadedText(pluginTypeId));
        }

        return null;
    }

    private async Task<PluginInstanceManager.CallExit> RefuseEntryAsync(PluginAssemblyPathSelection.Refused frameworkRefusal)
    {
        var (code, reason) = PluginInstanceManager.DescribeEntryRefusal(frameworkRefusal.Reason);
        await owner.AuditEntryRefusalAsync(instanceId, pluginTypeId, code, frameworkRefusal.Reason.RequiredRuntimeMajor, cancellationToken);
        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, reason);
        if (frameworkRefusal.Reason.UpgradeHostCures)
            owner.MarkHostUpgradeRequired(instanceId, reason);
        return owner.Faulted(instanceId, pluginTypeId, frameworkRefusal.Pin, frameworkRefusal.Pin, reason,
            occurrenceReason: code, repeatsOnBoot: true, upgradeHostCures: frameworkRefusal.Reason.UpgradeHostCures);
    }

    private void TakeSelectedEntry()
    {
        if (resolved is PluginAssemblyPathSelection.Resolved selectedEntry)
        {
            assemblyPath = selectedEntry.Path;
            pin = selectedEntry.Pin;
            if (selectedEntry.PinReadFailed)
            {
                owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null, PinUnreadable);
            }
        }
        else
        {
            assemblyPath = "";
            pin = null;
            if (((PluginAssemblyPathSelection.Missing)resolved).PinReadFailed)
                owner.RuntimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null, PinUnreadable);
        }
    }

    private PluginInstanceManager.CallExit? SelectNativeFactory()
    {
        switch (owner.SelectNativeType(instanceId, pluginTypeId, assemblyPath))
        {
            case Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused typeRefusal:
                owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, typeRefusal.Problem);
                if (typeRefusal.UpgradeHostCures)
                    owner.MarkHostUpgradeRequired(instanceId, typeRefusal.Problem);
                return owner.FaultedByRefusal(instanceId, pluginTypeId, pin, typeRefusal);
            case Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Selected selected:
                factory = selected.Factory;
                loadedVersion = selected.Version ?? pin;
                break;
        }

        return null;
    }

    private PluginInstanceManager.CallExit? SelectRegisteredFactory(RegisteredFactory? registered)
    {
        if (PluginInstanceManager.RunsInPool(resolved, registered))
        {
            var version = registered?.Version;
            var missing = Catalogue.NativePluginRefusals.AssemblyMissingProblem(pluginTypeId, version);
            owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, missing);
            return owner.Faulted(instanceId, pluginTypeId, version, version, missing,
                occurrenceReason: $"{Catalogue.NativePluginRefusals.AssemblyMissing}: {missing}");
        }

        factory = registered?.Factory;
        loadedVersion = registered?.Version;
        return null;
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
        var unreadableSecretFields = startConfig.Read.UnreadableFields;
        if (unreadableSecretFields.Count == 0)
            return null;

        var fields = string.Join(", ", unreadableSecretFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        var reason = $"Plugin instance {instanceId} cannot start because secret field(s) {fields} cannot be decrypted. Re-enter them or restore the data-protection key ring.";
        await issueRegistry.RaiseIssueAsync(
            "secret_unreadable",
            Reeve.PluginAbstractions.Repairs.IssueSeverity.Error,
            reason,
            fixHint: "Re-enter the named secret fields, or restore the data-protection key ring that encrypted them.",
            metadata: new Dictionary<string, object?> { ["fields"] = unreadableSecretFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray() },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, reason);
        return owner.Faulted(instanceId, pluginTypeId, recordVersion: loadedVersion, occurrenceVersion: loadedVersion, reason);
    }

    private async Task ResolvePermissionsAsync()
    {
        inPluginCode = true;
        builtInRequested = PluginRequestedPermissionsResolver.FromFactory(factory!);
        configSchema = factory!.ConfigurationSchema;
        inPluginCode = false;

        systemUserId = await owner.SystemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
        (repositoryId, requestedPermissions, provisional) = await owner.ResolveRequestedAsync(
            builtInRequested, pluginTypeId, logFailure: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (factory is Wasm.WasmPluginFactoryProxy)
        {
            config = PluginConfigRequiredFields.WithDeclaredDefaults(factory.ConfigurationSchema, config, blankIsMissing: true,
                PluginConfigHostFields.ReadBy(builtInRequested.Hosts.Concat(requestedPermissions.Hosts)));
        }
    }

    private PluginInstanceManager.CallExit? RefuseMissingRequiredFields()
    {
        if (factory is not Wasm.WasmPluginFactoryProxy
            || PluginConfigRequiredFields.Missing(factory.ConfigurationSchema, config) is not { Count: > 0 } missingFields)
            return null;

        var missingReason = new PluginRequiredFieldsMissingException(missingFields).Message;
        var missingLevel = missingReason == priorFaultMessage ? LogLevel.Debug : LogLevel.Warning;
        if (Logger.IsEnabled(missingLevel))
        {
            Logger.Log(
                missingLevel,
                "Plugin instance {InstanceId} ({PluginTypeId}) was not started at {Version}: {Reason}",
                instanceId, pluginTypeId, loadedVersion, missingReason);
        }

        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, missingReason);
        return owner.Faulted(instanceId, pluginTypeId, recordVersion: loadedVersion, occurrenceVersion: loadedVersion, missingReason);
    }

    private async Task CreateAndStartPluginAsync(DeviceIngestViewCache ingestViewCache, PluginIssueRegistry issueRegistry)
    {
        eventSink = owner.CreateEventSink(instanceId, pluginTypeId, ingestViewCache);

        var pluginLogger = owner.LoggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{instanceId:N}");

        hostServices = createdHostServices = await owner.HostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.SteadyState,
                InstanceId: instanceId,
                IdIsPluginInstance: true,
                RepositoryId: repositoryId,
                PluginTypeId: pluginTypeId,
                Requested: requestedPermissions,
                SystemUserId: systemUserId,
                Logger: pluginLogger,
                DeviceEvents: eventSink,
                IssueRegistry: issueRegistry,
                BuiltOn: builtOn,
                Config: config,
                ConfigSchema: configSchema),
            cancellationToken).ConfigureAwait(false);

        inPluginCode = true;
        var guestWithheldFields = startConfig.Read.SensitiveFields(
            PluginSensitiveFields.Union(factory!.ConfigurationSchema, startConfig.SensitiveFieldNamesJson));
        plugin = factory is Wasm.WasmPluginFactoryProxy wasmFactory
            ? wasmFactory.Create(instanceId, config, hostServices, guestWithheldFields)
            : factory.Create(instanceId, config, hostServices);

        var startingPlugin = starting = plugin;
        await owner.LifecycleCalls.CallAsync(instanceId, nameof(IReevePlugin.StartAsync), owner.LifecycleCalls.Deadline(),
            token => startingPlugin.StartAsync(token), cancellationToken).ConfigureAwait(false);
        started = true;
        inPluginCode = false;
    }

    private async Task ClearSecretUnreadableIssueAsync(PluginIssueRegistry issueRegistry)
    {
        try
        {
            await issueRegistry.ClearIssueAsync("secret_unreadable", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Could not clear the secret_unreadable repair issue of plugin instance {InstanceId}.", instanceId);
        }
    }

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
        if (starting is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPlugin { PoolId: { } poolId } pooled)
        {
            PluginInstanceManager.LogPluginInstanceStartedInPool(Logger, instanceId, pluginTypeId, poolId);
            if (pooled.AssignedElsewhere() is { } assignedPoolId)
            {
                _ = owner.RequestReloadForPool(instanceId, assignedPoolId);
            }
        }
        else
        {
            PluginInstanceManager.LogPluginInstanceStartedInPlace(Logger, instanceId, pluginTypeId);
        }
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
        var refusal = PluginInstanceManager.StartRefusalOf(ex, compatibilityWarning);
        var failure = refusal.Failure;
        var callFailure = ex as Pools.Pooled.PooledPluginCallException;
        var awayPoolId = callFailure?.AwayPoolId;
        var firstOfStretch = !Pools.Pooled.PooledCallFailures.WaitsForPool(ex) || owner.RecoveryBackoff.ReportNoPool(instanceId);
        var startFailureLevel = StartFailureLevel(firstOfStretch, awayPoolId, Pools.Pooled.PooledCallFailures.MetUnplacedType(ex));
        LogStartFailure(startFailureLevel, ex, failure, awayPoolId);

        if (!string.IsNullOrEmpty(pluginTypeId) && startFailureLevel == LogLevel.Error)
            owner.Metrics.RecordPluginError(pluginTypeId, ex.GetType().Name);
        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, failure, awayPoolId);
        if (refusal.HostUpgradeCures)
            owner.MarkHostUpgradeRequired(instanceId, failure);

        var occurrenceVersion = inPluginCode && !Pools.Pooled.PooledCallFailures.CarriesNoVersion(ex) ? loadedVersion : null;
        if (string.IsNullOrEmpty(pluginTypeId))
            return new PluginInstanceManager.CallExit(new CallResult.Failed(failure, null) { UpgradeHostCures = refusal.HostUpgradeCures }, ExceptionDispatchInfo.Capture(ex));

        var faulted = owner.Faulted(
            instanceId, pluginTypeId, loadedVersion, occurrenceVersion, failure, refusal.Occurrence,
            repeatsOnBoot: callFailure?.IsVerificationVerdict == true,
            upgradeHostCures: refusal.HostUpgradeCures, awayPoolId: awayPoolId, unsettledPoolId: callFailure?.UnsettledPoolId,
            occurrenceAlreadyRecorded: !firstOfStretch && awayPoolId is not null);
        return faulted with { Failure = ExceptionDispatchInfo.Capture(ex) };
    }

    private static LogLevel StartFailureLevel(bool firstOfStretch, string? awayPoolId, bool unplaced)
    {
        if (!firstOfStretch)
            return LogLevel.Debug;
        return awayPoolId is null && !unplaced ? LogLevel.Error : LogLevel.Information;
    }

    private void LogStartFailure(LogLevel startFailureLevel, Exception ex, string failure, string? awayPoolId)
    {
        if (startFailureLevel == LogLevel.Information && awayPoolId is null)
            PluginInstanceManager.LogStartWaitsForPlacement(Logger, instanceId, pluginTypeId);
        else if (startFailureLevel == LogLevel.Information)
            PluginInstanceManager.LogStartWaitsForPool(Logger, instanceId, pluginTypeId, awayPoolId!, (ex as Pools.Pooled.PooledPluginCallException)?.Absence!);
        else if (Logger.IsEnabled(startFailureLevel))
        {
            if (compatibilityWarning is null)
                Logger.Log(startFailureLevel, ex, "Failed to start plugin instance {InstanceId} ({PluginTypeId}).", instanceId, pluginTypeId);
            else
                Logger.Log(startFailureLevel, ex, "Failed to start plugin instance {InstanceId} ({PluginTypeId}): {Failure}", instanceId, pluginTypeId, failure);
        }
    }
}
