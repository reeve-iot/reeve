using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Repairs;
using Reeve.Application.Versioning;
using Reeve.Application.Telemetry;
using Microsoft.Extensions.Options;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using StackExchange.Redis;
using Reeve.Application.Secrets;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins;

using RunningEntry = (Reeve.PluginAbstractions.IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, PluginLoadContext? LoadContext, string AssemblyPath, Reeve.PluginAbstractions.IPluginFactory Factory, Reeve.PluginAbstractions.IPluginHostServices HostServices, long Incarnation);

public abstract record PluginInstalledAssemblyResolution
{
    private PluginInstalledAssemblyResolution() { }
    public sealed record Found(string Path) : PluginInstalledAssemblyResolution;
    public sealed record Refused(Reeve.Application.Versioning.PluginEntry.Refused Reason) : PluginInstalledAssemblyResolution;
    public sealed record Missing : PluginInstalledAssemblyResolution;
}

internal abstract record PluginAssemblyPathSelection
{
    private PluginAssemblyPathSelection() { }
    internal sealed record Resolved(string Path, string? Pin, bool PinReadFailed) : PluginAssemblyPathSelection;
    internal sealed record Refused(
        Reeve.Application.Versioning.PluginEntry.Refused Reason, string? Pin) : PluginAssemblyPathSelection;
    internal sealed record Missing(bool PinReadFailed) : PluginAssemblyPathSelection;
}

public sealed partial class PluginInstanceManager(
    PluginRegistry pluginRegistry,
    IOptions<PluginsOptions> pluginsOptions,
    InfrastructureDeviceStateFeed deviceStateFeed,
    InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
    InfrastructureDeviceEventFeed deviceEventFeed,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IServiceScopeFactory serviceScopeFactory,
    ILoggerFactory loggerFactory,
    IPluginHostServicesFactory hostServicesFactory,
    IPluginSystemUserResolver systemUserResolver,
    ISystemClock systemClock,
    ILogger<PluginInstanceManager> logger,
    DomainMetrics domainMetrics,
    IPluginPreflightValidator preflightValidator,
    ICompatibilityEnforcer compatibilityEnforcer,
    IPluginInstanceRowStore instanceRows,
    TimeProvider timeProvider,
    Reeve.Infrastructure.Cluster.ReplicaEligibility eligibility,
    Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard generationGuard,
    PluginRuntimeRecords runtimeRecords,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    ISystemAlertBus? systemAlertBus = null,
    IPluginReloadGuard? reloadGuard = null,
    IHostApplicationLifetime? lifetime = null,
    Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes? pooledTypes = null) : IPluginInstanceManager, IOutputPluginsByType, IRunningPluginGrants, IRunningPluginInstances, IPluginFaultSnapshot, Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter
{
    internal static readonly TimeSpan DrainCaptureBudget = TimeSpan.FromSeconds(5);
    internal TimeSpan UnloadWait { get; set; } = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LifecycleCallBudget = PluginLifecycleCall.Budget;
    internal const string PreviousCopyStillRunning =
        "The previous copy of this instance has not finished stopping or starting; the instance cannot start again until that call returns or the backend restarts.";

    private CancellationToken StoppingToken => lifetime?.ApplicationStopping ?? CancellationToken.None;
    private readonly TimeProvider _timeProvider = timeProvider;

    private long _nextIncarnation;

    private readonly ConcurrentDictionary<Guid, (IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, PluginLoadContext? LoadContext, string AssemblyPath, IPluginFactory Factory, IPluginHostServices HostServices, long Incarnation)> runningPlugins = new();

    private readonly ConcurrentDictionary<string, string> installedVersionByPath = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<Guid, (string PluginTypeId, string ErrorMessage)> faultedPlugins = new();
    private readonly PluginAbandonedCalls abandonedCalls = new();
    private readonly SecretReferenceWaitTracker secretWaits = new();
    private readonly PluginRecoveryBackoff recoveryBackoff = new();

    private readonly ConcurrentDictionary<Guid, (string PluginTypeId, string ErrorMessage)> faultsStandingDuringAttempt = new();
    private readonly object standingFaultsGate = new();

    private readonly ConcurrentDictionary<Guid, IReadOnlyCollection<string>> instanceGrantedCodes = new();

    private readonly ConcurrentDictionary<Guid, PluginGrantSnapshot> instanceGrantSnapshots = new();

    private readonly ConcurrentDictionary<Guid, RunningInstanceRevision> instanceRevisions = new();

    private long readSequences;

    private readonly ConcurrentDictionary<string, string> loadedAssemblyShas = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<Guid, (ActivationRemedy Remedy, string? Reason)> remedies = new();

    private readonly IReadOnlyList<string> pluginRoots = ResolveRoots(pluginsOptions.Value);

    private static IReadOnlyList<string> ResolveRoots(PluginsOptions options)
    {
        string Resolve(string dir) => Path.IsPathRooted(dir)
            ? dir
            : Path.Combine(AppContext.BaseDirectory, dir);

        var bundled = string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory;
        var roots = new List<string> { Resolve(bundled) };
        if (!string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
            roots.Add(Resolve(options.CustomPluginsDirectory!));
        return roots;
    }

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> lastStartedAtUtc = new();
    private readonly ConcurrentDictionary<Guid, int> restartCounts = new();

    public async Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var answer = await AwaitStartAsync(instanceId, cancellationToken, LaneRole.OwnerThrowing).ConfigureAwait(false);
        Deliver(answer, cancellationToken);
    }

    public async Task<CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        (await AwaitStartAsync(instanceId, cancellationToken, LaneRole.OwnerResult).ConfigureAwait(false)).Result;

    private async Task<LaneAnswer> AwaitStartAsync(Guid id, CancellationToken ct, LaneRole ownerRole)
    {
        if (ct.IsCancellationRequested)
            return LaneAnswers.ForOwnCancel(LaneRequestKind.Start, ownerRole, IsStopping);
        recoveryBackoff.Reset(id);
        var (how, completion) = RequestStart(id, ct);
        if (how is StartRequest.Enqueued or StartRequest.Answered)
            return LaneAnswers.Answer(await completion.ConfigureAwait(false), ownerRole);
        try
        {
            var joinerRole = ownerRole == LaneRole.OwnerResult ? LaneRole.JoinerResult : LaneRole.JoinerThrowing;
            return LaneAnswers.Answer(await completion.WaitAsync(ct).ConfigureAwait(false), joinerRole);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return LaneAnswers.ForOwnCancel(LaneRequestKind.Start, ownerRole == LaneRole.OwnerResult ? LaneRole.JoinerResult : LaneRole.JoinerThrowing, IsStopping); }
    }

    private static void Deliver(LaneAnswer answer, CancellationToken cancellationToken)
    {
        if (answer.Throw == AnswerThrow.Cancellation) throw new OperationCanceledException(cancellationToken);
        if (answer.Throw == AnswerThrow.Failure) answer.Failure!.Throw();
    }

    public async Task<int> RecoverEnabledInstancesAsync(CancellationToken cancellationToken)
    {
        if (!runtimeRecords.IsBootFinished)
        {
            return 0;
        }

        var enabledInstances = await instanceRows.LoadEnabledAsync(cancellationToken).ConfigureAwait(false);

        var needingRecovery = SelectInstancesNeedingRecovery(enabledInstances);
        if (needingRecovery.Count == 0)
        {
            return 0;
        }

        var requested = 0;
        foreach (var instanceId in needingRecovery)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previousReason = faultedPlugins.TryGetValue(instanceId, out var fault) ? fault.ErrorMessage : null;
            if (!TryRequestStart(instanceId, out var completion))
                continue;
            logger.LogWarning(
                "Enabled plugin instance {InstanceId} is not running on this replica (reason: {Reason}); re-attempting start.",
                instanceId, previousReason ?? "never registered");
            requested++;
            _ = ObserveRecoveryAsync(instanceId, completion);
        }

        return requested;
    }

    private async Task ObserveRecoveryAsync(Guid instanceId, Task<LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok:
                    logger.LogInformation("Recovered previously-stranded plugin instance {InstanceId}.", instanceId);
                    break;
                case CallResult.Failed:
                    LogRecoveryFailedAgain(instanceId, answer.Failure?.SourceException);
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                case CallResult.NotStarted:
                case CallResult.NotApplicable:
                    logger.LogDebug("Recovery start for plugin instance {InstanceId} ended without starting.", instanceId);
                    break;
            }
        }
        catch (Exception ex)
        {
            LogRecoveryFailedAgain(instanceId, ex);
        }
    }

    private void LogRecoveryFailedAgain(Guid instanceId, Exception? failure)
    {
        if (recoveryBackoff.RetryAt(instanceId) is { } retryAt)
            logger.LogWarning(failure, "Recovery start for plugin instance {InstanceId} failed again; the next retry is due at {RetryAtUtc}.",
                instanceId, retryAt);
        else
            logger.LogWarning(failure, "Recovery start for plugin instance {InstanceId} failed again; the next sweep retries it.", instanceId);
    }

    IReadOnlyList<Guid> Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter.SelectInstancesNeedingRecovery(
        IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances) => SelectInstancesNeedingRecovery(enabledInstances);

    bool Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter.TryRequestStart(Guid instanceId, out Task<LaneAnswer> completion) =>
        TryRequestStart(instanceId, out completion);

    internal bool TryRequestStart(Guid instanceId, out Task<LaneAnswer> completion)
    {
        var (how, requested) = RequestStart(instanceId);
        completion = ObserveAnswerAsync(requested);
        return how == StartRequest.Enqueued;
    }

    private static async Task<LaneAnswer> ObserveAnswerAsync(Task<LaneOutcome> completion) =>
        LaneAnswers.Answer(await completion.ConfigureAwait(false), LaneRole.Observer);

    internal IReadOnlyList<Guid> SelectInstancesNeedingRecovery(IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances)
        => enabledInstances
            .Where(instance => !runningPlugins.ContainsKey(instance.Id))
            .Where(instance => !abandonedCalls.IsPending(instance.Id))
            .Where(instance => secretWaits.IsRetryDue(instance.Id, systemClock.UtcNow))
            .Where(instance => recoveryBackoff.IsRetryDue(instance.Id, systemClock.UtcNow))
            .Where(instance => !pluginRegistry.IsInstanceless(instance.PluginTypeId))
            .Select(instance => instance.Id)
            .Distinct()
            .ToList();

    private async Task<CallExit> StartInstanceInternalAsync(Guid instanceId, PluginLoadContext? existingLoadContext, InstanceLane lane, LaneOperation op)
    {
        op.StartHalfBegan = true;
        var carriedFault = CarryStandingFault(instanceId);
        try
        {
            var exit = await StartInstanceAttemptAsync(instanceId, existingLoadContext, lane, op).ConfigureAwait(false);
            if (exit.Result is CallResult.Ok)
                recoveryBackoff.Reset(instanceId);
            else if (exit.Result is CallResult.Failed)
                recoveryBackoff.RecordFailure(instanceId, op.ReadRevision, pluginsOptions.Value.InstanceSweepInterval, systemClock.UtcNow);
            return exit;
        }
        finally
        {
            DropCarriedFault(instanceId, carriedFault);
        }
    }

    private bool CarryStandingFault(Guid instanceId)
    {
        lock (standingFaultsGate)
        {
            if (faultsStandingDuringAttempt.ContainsKey(instanceId)
                || !faultedPlugins.TryGetValue(instanceId, out var standing))
                return false;
            faultsStandingDuringAttempt[instanceId] = standing;
            return true;
        }
    }

    private void DropCarriedFault(Guid instanceId, bool carriedFault)
    {
        if (!carriedFault)
            return;
        lock (standingFaultsGate)
            faultsStandingDuringAttempt.TryRemove(instanceId, out _);
    }

    private async Task<CallExit> StartInstanceAttemptAsync(Guid instanceId, PluginLoadContext? existingLoadContext, InstanceLane lane, LaneOperation op)
    {
        var cancellationToken = op.StartToken;
        if (runningPlugins.ContainsKey(instanceId))
        {
            logger.LogWarning("Plugin instance {InstanceId} is already running.", instanceId);
            return new CallExit(new CallResult.Ok(RunningVersionOf(instanceId)), null);
        }

        string? priorFaultMessage = null;
        (string PluginTypeId, string ErrorMessage) priorFault = default;
        InstanceRecord? priorFaultRecord = null;

        string pluginTypeId = "";
        PluginLoadContext? allocatedLoadContext = null;
        InfrastructureDeviceEventSink? eventSink = null;
        IReevePlugin? plugin = null;
        IPluginFactory? factory = null;
        IPluginHostServices? createdHostServices = null;
        var started = false;
        var inPluginCode = false;
        string? loadedVersion = null;
        string? compatibilityWarning = null;
        long startedOnRevision = 0;
        long startedOnReadSeq = 0;
        Reeve.Cluster.IGeneration? builtOn = null;

        try
        {
            IReadOnlyDictionary<string, string> config;
            string? instanceSensitiveFieldNamesJson;
            IReadOnlySet<string> unreadableSecretFields;
            InstanceConfigReadResult configRead;
            {
                lock (lane.Gate)
                {
                    if (!op.MayStart)
                        return CallExit.Abandon();
                    op.ReadSeq = startedOnReadSeq = Interlocked.Increment(ref readSequences);
                }
                builtOn = generationGuard.BeginBuild();
                var pluginInstance = await instanceRows.LoadForStartAsync(instanceId, builtOn, cancellationToken).ConfigureAwait(false);
                if (!op.MayStart)
                    return CallExit.Abandon();
                if (faultedPlugins.TryRemove(instanceId, out priorFault))
                {
                    priorFaultMessage = priorFault.ErrorMessage;
                    priorFaultRecord = runtimeRecords.Get(instanceId);
                }
                if (pluginInstance is null)
                {
                    return await RefuseRowAsync(instanceId, lane, op, pluginTypeId: null, NotStartedReason.RowGone).ConfigureAwait(false);
                }

                pluginTypeId = pluginInstance.Value.PluginTypeId;
                startedOnRevision = pluginInstance.Value.ConfigRevision;
                lock (lane.Gate)
                    op.ReadRevision = startedOnRevision;
                if (!pluginInstance.Value.IsEnabled)
                {
                    return await RefuseRowAsync(instanceId, lane, op, pluginTypeId, NotStartedReason.RowDisabled).ConfigureAwait(false);
                }
                if (pluginRegistry.IsInstanceless(pluginTypeId) && pluginRegistry.FindRegistered(pluginTypeId) is null)
                {
                    return SkipInstanceless(instanceId, pluginTypeId);
                }

                if (abandonedCalls.IsPending(instanceId))
                {
                    logger.LogWarning("Plugin instance {InstanceId} ({PluginTypeId}) NOT started: {Reason}",
                        instanceId, pluginTypeId, PreviousCopyStillRunning);
                    if (priorFaultMessage is not null)
                        faultedPlugins[instanceId] = priorFault;
                    return Faulted(instanceId, pluginTypeId, recordVersion: null, occurrenceVersion: null, PreviousCopyStillRunning);
                }

                runtimeRecords.SetStarting(instanceId, pluginTypeId);

                if (PluginRepositoryService.IsReservedPluginTypeId(pluginTypeId))
                {
                    logger.Log(recoveryBackoff.IsNewRefusal(instanceId, "reserved_plugin_type_id") ? LogLevel.Error : LogLevel.Debug,
                        "Plugin instance {InstanceId} NOT started: its plugin type '{PluginTypeId}' is reserved "
                        + "(an api/plugins route segment or the platform's own plugin type id). Uninstall it and "
                        + "re-install the plugin under a different plugin type id.",
                        instanceId, pluginTypeId);
                    faultedPlugins[instanceId] = (pluginTypeId, "reserved_plugin_type_id");
                    return Faulted(instanceId, pluginTypeId, recordVersion: null, occurrenceVersion: null, "reserved_plugin_type_id");
                }
            }

            string assemblyPath;
            string? pin;
            if (existingLoadContext is not null)
            {
                assemblyPath = existingLoadContext.PluginPath;
                pin = installedVersionByPath.TryGetValue(assemblyPath, out var known) ? known : null;
            }
            else
            {
                var resolved = ResolveAssemblyPathAndPin(pluginTypeId);
                if (resolved is PluginAssemblyPathSelection.Refused frameworkRefusal)
                {
                    var (code, reason) = DescribeEntryRefusal(frameworkRefusal.Reason);
                    await AuditEntryRefusalAsync(instanceId, pluginTypeId, code, frameworkRefusal.Reason.RequiredRuntimeMajor, cancellationToken);
                    faultedPlugins[instanceId] = (pluginTypeId, reason);
                    if (frameworkRefusal.Reason.UpgradeHostCures)
                        MarkHostUpgradeRequired(instanceId, reason);
                    return Faulted(instanceId, pluginTypeId, frameworkRefusal.Pin, frameworkRefusal.Pin, reason,
                        occurrenceReason: code);
                }
                if (resolved is PluginAssemblyPathSelection.Resolved selectedEntry)
                {
                    assemblyPath = selectedEntry.Path;
                    pin = selectedEntry.Pin;
                    if (selectedEntry.PinReadFailed)
                    {
                        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null,
                            "the installed version could not be read; the newest version on disk was used");
                    }
                }
                else
                {
                    assemblyPath = "";
                    pin = null;
                    if (((PluginAssemblyPathSelection.Missing)resolved).PinReadFailed)
                        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null,
                            "the installed version could not be read; the newest version on disk was used");
                }
            }

            var registered = string.IsNullOrEmpty(assemblyPath) ? pluginRegistry.FindRegistered(pluginTypeId) : null;

            var judgeAt = registered is null ? pin : registered.Version;
            var judged = await RefuseIncompatibleAsync(instanceId, pluginTypeId, judgeAt, cancellationToken);
            if (judged.Refused is { } refused)
            {
                return refused;
            }
            compatibilityWarning = judged.Warning;

            (factory, var loadContext, var allocated) = await ObtainFactoryAsync(
                instanceId, pluginTypeId, assemblyPath, pin, existingLoadContext, cancellationToken).ConfigureAwait(false);
            if (allocated)
                allocatedLoadContext = loadContext;
            if (factory != null)
                loadedVersion = pin;

            if (factory == null)
            {
                if (registered is null && (registered = pluginRegistry.FindRegistered(pluginTypeId)) is not null
                    && !string.Equals(registered.Version, judgeAt, StringComparison.Ordinal))
                {
                    var judgedFallback = await RefuseIncompatibleAsync(instanceId, pluginTypeId, registered.Version, cancellationToken);
                    if (judgedFallback.Refused is { } refusedFallback)
                    {
                        UnloadAfterFailedStart(allocatedLoadContext, instanceId, factory);
                        return refusedFallback;
                    }
                    compatibilityWarning = judgedFallback.Warning;
                }

                factory = registered?.Factory;
                loadedVersion = registered?.Version;
            }

            if (factory == null)
            {
                if (pluginRegistry.IsInstanceless(pluginTypeId))
                {
                    return SkipInstanceless(instanceId, pluginTypeId);
                }

                throw new InvalidOperationException($"Plugin type '{pluginTypeId}' is not loaded.");
            }

            runtimeRecords.SetStartingVersion(instanceId, pluginTypeId, loadedVersion);

            inPluginCode = true;
            var declaredPluginTypeId = factory.PluginTypeId;
            inPluginCode = false;
            if (!string.Equals(declaredPluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            {
                if (recoveryBackoff.IsNewRefusal(instanceId, $"identity_mismatch: {declaredPluginTypeId}"))
                {
                    using var auditScope = serviceScopeFactory.CreateScope();
                    var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await auditWriter.WriteAsync(new AuditEntry(
                        null,
                        "plugin.load.identity_mismatch",
                        "PluginInstance",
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

            inPluginCode = true;
            var sensitiveFields = factory.ConfigurationSchema
                .Where(field => field.Sensitive)
                .Select(field => field.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            inPluginCode = false;
            if (sensitiveFields.Length > 0)
            {
                using var migrationScope = serviceScopeFactory.CreateScope();
                await migrationScope.ServiceProvider.GetRequiredService<PluginSensitiveConfigMigrator>()
                    .EncryptInstanceAsync(instanceId, pluginTypeId, sensitiveFields, cancellationToken)
                    .ConfigureAwait(false);
            }

            using (var configScope = serviceScopeFactory.CreateScope())
            {
                var dbContext = configScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var settingsStore = configScope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
                configRead = await settingsStore.ReadInstanceConfigAsync(instanceId, cancellationToken).ConfigureAwait(false);
                config = configRead.Config;
                unreadableSecretFields = configRead.UnreadableFields;
                instanceSensitiveFieldNamesJson = await dbContext.PluginInstances.AsNoTracking()
                    .Where(pi => pi.Id == instanceId)
                    .Select(pi => pi.SensitiveFieldNamesJson)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            }

            if (config.Values.Any(value => SecretReferenceParser.IsReference(value)))
            {
                var secretResolver = serviceScopeFactory.CreateScope();
                try
                {
                    var resolver = secretResolver.ServiceProvider.GetRequiredService<Reeve.Application.Secrets.ISecretResolver>();
                    var sensitive = Reeve.Infrastructure.Secrets.SecretBearingFields.Of(factory.ConfigurationSchema,
                        PluginSensitiveFields.Union(null, instanceSensitiveFieldNamesJson)).Names;
                    var nonSensitiveReference = config.FirstOrDefault(pair => SecretReferenceParser.IsReference(pair.Value)
                        && !sensitive.Contains(pair.Key));
                    var failingReference = string.IsNullOrEmpty(nonSensitiveReference.Value)
                        ? "ref:unknown" : nonSensitiveReference.Value;
                    try
                    {
                        config = await Reeve.Application.Secrets.SecretReferenceMerge.ResolveAsync(
                            config, sensitive,
                            async (reference, ct) =>
                            {
                                if (string.IsNullOrEmpty(nonSensitiveReference.Value))
                                    failingReference = "ref:" + reference;
                                return (await resolver.ResolveAsync(reference, ct).ConfigureAwait(false)).Value;
                            },
                            cancellationToken).ConfigureAwait(false);
                        secretWaits.Clear(instanceId);
                    }
                    catch (Reeve.Application.Secrets.SecretProviderException ex)
                    {
                        var failure = secretWaits.RecordFailure(instanceId, failingReference, ex.Kind, systemClock.UtcNow);
                        var reason = failure.State.Reason;
                        faultedPlugins[instanceId] = (pluginTypeId, reason);
                        if (failure.ReasonChanged)
                        {
                            var audit = secretResolver.ServiceProvider.GetRequiredService<Reeve.Application.Auditing.IAuditWriter>();
                            await audit.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "secrets.resolve_failed", "PluginInstance", instanceId,
                                new { reference = failingReference, failure = ex.Kind.ToString() }), cancellationToken).ConfigureAwait(false);
                        }
                        throw;
                    }
                }
                finally
                {
                    secretResolver.Dispose();
                }
            }
            else
            {
                secretWaits.Clear(instanceId);
            }

            var issueRegistry = new PluginIssueRegistry(
                instanceId,
                serviceScopeFactory,
                systemClock,
                loggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{instanceId:N}.IssueRegistry"),
                systemAlertBus);

            if (unreadableSecretFields.Count > 0)
            {
                var fields = string.Join(", ", unreadableSecretFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
                var reason = $"Plugin instance {instanceId} cannot start because secret field(s) {fields} cannot be decrypted. Re-enter them or restore the data-protection key ring.";
                await issueRegistry.RaiseIssueAsync(
                    "secret_unreadable",
                    Reeve.PluginAbstractions.Repairs.IssueSeverity.Error,
                    reason,
                    fixHint: "Re-enter the named secret fields, or restore the data-protection key ring that encrypted them.",
                    metadata: new Dictionary<string, object?> { ["fields"] = unreadableSecretFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray() },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                faultedPlugins[instanceId] = (pluginTypeId, reason);
                UnloadAfterFailedStart(allocatedLoadContext, instanceId, factory);
                return Faulted(instanceId, pluginTypeId, recordVersion: loadedVersion, occurrenceVersion: loadedVersion, reason);
            }

            inPluginCode = true;
            var builtInRequested = PluginRequestedPermissionsResolver.FromFactory(factory);
            var configSchema = factory.ConfigurationSchema;
            inPluginCode = false;

            var systemUserId = await systemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
            var (repositoryId, requestedPermissions, provisional) = await ResolveRequestedAsync(
                builtInRequested, pluginTypeId, cancellationToken, logFailure: true).ConfigureAwait(false);

            if (factory is Wasm.WasmPluginFactoryProxy)
            {
                config = PluginConfigRequiredFields.WithDeclaredDefaults(factory.ConfigurationSchema, config, blankIsMissing: true,
                    PluginConfigHostFields.ReadBy(builtInRequested.Hosts.Concat(requestedPermissions.Hosts)));
            }

            if (factory is Wasm.WasmPluginFactoryProxy
                && PluginConfigRequiredFields.Missing(factory.ConfigurationSchema, config) is { Count: > 0 } missingFields)
            {
                var missingReason = new PluginRequiredFieldsMissingException(missingFields).Message;
                logger.Log(
                    missingReason == priorFaultMessage ? LogLevel.Debug : LogLevel.Warning,
                    "Plugin instance {InstanceId} ({PluginTypeId}) was not started at {Version}: {Reason}",
                    instanceId, pluginTypeId, loadedVersion, missingReason);
                faultedPlugins[instanceId] = (pluginTypeId, missingReason);
                UnloadAfterFailedStart(allocatedLoadContext, instanceId, factory);
                return Faulted(instanceId, pluginTypeId, recordVersion: loadedVersion, occurrenceVersion: loadedVersion, missingReason);
            }

            using var ingestViewScope = serviceScopeFactory.CreateScope();
            var ingestViewCache = ingestViewScope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();
            eventSink = new InfrastructureDeviceEventSink(
                instanceId,
                serviceScopeFactory,
                ingestViewCache,
                deviceStateFeed,
                typedDeviceStateFeed,
                deviceEventFeed,
                systemClock,
                loggerFactory.CreateLogger<InfrastructureDeviceEventSink>(),
                pluginTypeId,
                ownershipIndex);

            var pluginLogger = loggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{instanceId:N}");

            var hostServices = createdHostServices = await hostServicesFactory.CreateAsync(
                new PluginHostServicesContext(
                    PluginHostServicesFlow.SteadyState,
                    InstanceId: instanceId,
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
            var guestWithheldFields = configRead.SensitiveFields(
                PluginSensitiveFields.Union(factory.ConfigurationSchema, instanceSensitiveFieldNamesJson));
            plugin = factory is Wasm.WasmPluginFactoryProxy wasmFactory
                ? wasmFactory.Create(instanceId, config, hostServices, guestWithheldFields)
                : factory.Create(instanceId, config, hostServices);

            var starting = plugin;
            await CallPluginAsync(instanceId, nameof(IReevePlugin.StartAsync), LifecycleDeadline(), cancellationToken,
                token => starting.StartAsync(token)).ConfigureAwait(false);
            started = true;
            inPluginCode = false;
            await ActivateWorkloadIngestionAsync(instanceId).ConfigureAwait(false);
            try
            {
                await issueRegistry.ClearIssueAsync("secret_unreadable", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not clear the secret_unreadable repair issue of plugin instance {InstanceId}.", instanceId);
            }

            var snapshot = PluginGrantSnapshot.Of(hostServices) is { } grantSnapshot
                ? WithProvisionalResolver(
                    grantSnapshot, provisional,
                    async ct => await ResolveRequestedAsync(builtInRequested, pluginTypeId, ct, logFailure: false).ConfigureAwait(false))
                : null;
            var entry = (plugin, eventSink, pluginTypeId, loadContext, assemblyPath, factory, hostServices,
                Interlocked.Increment(ref _nextIncarnation));
            if (!TryPublish(instanceId, lane, op, entry, hostServices.GrantedPermissions, snapshot,
                    new RunningInstanceRevision(instanceId, startedOnReadSeq, startedOnRevision), builtOn))
            {
                op.CancelStart();
                throw new OperationCanceledException(op.StartToken);
            }
            plugin = null;
            eventSink = null;
            createdHostServices = null;
            lastStartedAtUtc[instanceId] = systemClock.UtcNow;
            remedies.TryRemove(instanceId, out _);
            restartCounts.AddOrUpdate(instanceId, 0, (_, current) => current + 1);
            runtimeRecords.SetFinal(instanceId, pluginTypeId, loadedVersion, InstanceStatus.Running);
            if (factory is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactory)
            {
                logger.LogInformation("Plugin instance {InstanceId} ({PluginTypeId}) started in the default pool.", instanceId, pluginTypeId);
            }
            else
            {
                logger.LogInformation("Plugin instance {InstanceId} ({PluginTypeId}) started in isolated ALC context.", instanceId, pluginTypeId);
            }
            _ = RequestSessionResyncAsync(instanceId);

            if (!string.IsNullOrEmpty(assemblyPath))
            {
                try
                {
                    var sha = await PluginAssemblyShaHasher.ComputeAsync(assemblyPath, StoppingToken);
                    loadedAssemblyShas[assemblyPath] = sha;
                    logger.LogDebug("Computed SHA-256 for {AssemblyPath}: {Sha}", assemblyPath, sha);
                }
                catch (Exception shaEx)
                {
                    logger.LogWarning(shaEx, "Could not compute SHA-256 for assembly {AssemblyPath}. SHA tracking will be populated after the next reload.", assemblyPath);
                }
            }

            return new CallExit(new CallResult.Ok(loadedVersion), null);
        }
        catch (Exception ex)
        {
            var abandonedStart = (ex as PluginLifecycleOverrunException)?.Abandoned;
            if (started && plugin is not null)
            {
                await StopAndDisposeUnpublishedPluginAsync(instanceId, plugin, op.StopToken).ConfigureAwait(false);
                plugin = null;
            }
            if (abandonedStart is not null && plugin is not null)
            {
                DisposePluginOnceCallEnds(abandonedStart, plugin, instanceId, stopAfterLateStart: true);
                plugin = null;
            }
            await DisposePluginQuietlyAsync(plugin, instanceId, LifecycleDeadline()).ConfigureAwait(false);
            if (createdHostServices is IAsyncDisposable hostServicesDisposable)
                await DisposeQuietlyAsync(hostServicesDisposable, instanceId).ConfigureAwait(false);
            await DisposeQuietlyAsync(eventSink, instanceId).ConfigureAwait(false);
            await RetireWorkloadIngestionAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
            UnloadAfterFailedStart(allocatedLoadContext, instanceId, factory);

            if (IsCallerCancellation(ex, cancellationToken)
                || (abandonedStart is not null && (cancellationToken.IsCancellationRequested || IsStopping)))
            {
                logger.LogInformation("Start of plugin instance {InstanceId} ({PluginTypeId}) was cancelled.", instanceId, pluginTypeId);
                if (priorFaultRecord is { } before)
                {
                    faultedPlugins[instanceId] = priorFault;
                    runtimeRecords.SetFinal(instanceId, before.PluginTypeId, before.Version, before.Status);
                }
                else if (!string.IsNullOrEmpty(pluginTypeId))
                {
                    runtimeRecords.SetFinal(instanceId, pluginTypeId, loadedVersion, InstanceStatus.Stopped);
                }

                return CallExit.Abandon();
            }

            var failure = WarnedStartFailure(ex.Message, compatibilityWarning);
            if (compatibilityWarning is null)
                logger.LogError(ex, "Failed to start plugin instance {InstanceId} ({PluginTypeId}).", instanceId, pluginTypeId);
            else
                logger.LogError(ex, "Failed to start plugin instance {InstanceId} ({PluginTypeId}): {Failure}", instanceId, pluginTypeId, failure);
            if (!string.IsNullOrEmpty(pluginTypeId))
                domainMetrics.RecordPluginError(pluginTypeId, ex.GetType().Name);
            faultedPlugins[instanceId] = (pluginTypeId, failure);
            if (compatibilityWarning is not null)
                MarkHostUpgradeRequired(instanceId, failure);

            var occurrenceVersion = inPluginCode ? loadedVersion : null;
            if (string.IsNullOrEmpty(pluginTypeId))
                return new CallExit(new CallResult.Failed(failure, null), ExceptionDispatchInfo.Capture(ex));

            var faulted = Faulted(instanceId, pluginTypeId, loadedVersion, occurrenceVersion, failure);
            return faulted with { Failure = ExceptionDispatchInfo.Capture(ex) };
        }
    }

    private CallExit SkipInstanceless(Guid instanceId, string pluginTypeId)
    {
        logger.LogInformation(
            "Plugin instance {InstanceId}: type '{PluginTypeId}' is registration-only (e.g. a workflow-block or trigger provider) and has no runnable instance; skipping start.",
            instanceId, pluginTypeId);
        runtimeRecords.Remove(instanceId);
        return new CallExit(new CallResult.NotApplicable(), null);
    }

    private async Task<CallExit> RefuseRowAsync(
        Guid instanceId, InstanceLane lane, LaneOperation op, string? pluginTypeId, NotStartedReason reason)
    {
        secretWaits.Clear(instanceId);
        RunningEntry? detached;
        lock (lane.Gate)
            op.Detached = detached = Detach(instanceId);
        detached = op.TakeDetached();
        await StopCoreAsync(instanceId, detached, op.StopToken).ConfigureAwait(false);
        if (reason == NotStartedReason.RowGone)
        {
            runtimeRecords.Remove(instanceId);
        }

        logger.LogInformation(
            "Plugin instance {InstanceId} ({PluginTypeId}) was not started: its row is {Row}.",
            instanceId, pluginTypeId ?? "unknown", reason == NotStartedReason.RowGone ? "gone" : "disabled");
        return new CallExit(new CallResult.NotStarted(reason), null);
    }

    internal static string WarnedStartFailure(string failure, string? compatibilityWarning) =>
        compatibilityWarning is null
            ? failure
            : $"incompatible_host_version: this version {compatibilityWarning} It was loaded only because compatibility is set to warn, "
              + $"and its start failed: {failure} Upgrade the backend, or install a release this host supports.";

    private async Task<(CallExit? Refused, string? Warning)> RefuseIncompatibleAsync(
        Guid instanceId, string pluginTypeId, string? version, CancellationToken cancellationToken)
    {
        var (range, judgedVersion) = await ResolvePluginCompatibilityAsync(pluginTypeId, version, cancellationToken);
        var decision = compatibilityEnforcer.Evaluate(range, out var compatReason);
        if (decision != CompatibilityDecision.Allowed)
        {
            var newRefusal = recoveryBackoff.IsNewRefusal(instanceId, $"compatibility.{decision}: {compatReason}");
            logger.Log(
                !newRefusal ? LogLevel.Debug : decision == CompatibilityDecision.Blocked ? LogLevel.Error : LogLevel.Warning,
                "Plugin instance {InstanceId} ({PluginTypeId}) compatibility: {Reason}",
                instanceId, pluginTypeId, compatReason);

            if (newRefusal)
            {
                using var auditScope = serviceScopeFactory.CreateScope();
                var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await auditWriter.WriteAsync(new AuditEntry(
                    null,
                    decision == CompatibilityDecision.Blocked ? "plugin.compatibility.blocked" : "plugin.compatibility.warned",
                    "PluginInstance",
                    instanceId,
                    new { instanceId, pluginTypeId, reason = compatReason }), cancellationToken);
            }

            if (decision == CompatibilityDecision.Blocked)
            {
                faultedPlugins[instanceId] = (pluginTypeId, compatReason ?? "incompatible host version");
                MarkHostUpgradeRequired(instanceId, compatReason ?? "incompatible host version");
                return (Faulted(instanceId, pluginTypeId, recordVersion: version, occurrenceVersion: judgedVersion,
                    compatReason ?? "incompatible host version"), null);
            }

            return (null, compatReason ?? "is outside this host's compatibility range.");
        }

        return (null, null);
    }

    private CallExit Faulted(Guid instanceId, string pluginTypeId, string? recordVersion, string? occurrenceVersion,
        string reason, string? occurrenceReason = null)
    {
        runtimeRecords.SetFinal(instanceId, pluginTypeId, recordVersion, InstanceStatus.Faulted);
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), occurrenceVersion,
            occurrenceReason ?? reason);
        return new CallExit(new CallResult.Failed(reason, occurrenceVersion), null);
    }

    private bool IsStopping => runtimeRecords.IsStopping || StoppingToken.IsCancellationRequested;

    private bool IsCallerCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && (cancellationToken.IsCancellationRequested || IsStopping);

    private CallResult CancellationResult() =>
        IsStopping ? new CallResult.Refused(RefusalKind.Stopping) : new CallResult.Cancelled();

    private CallResult Finish(CallResult result) =>
        IsStopping && result is not (CallResult.Ok or CallResult.Stopped) ? new CallResult.Refused(RefusalKind.Stopping) : result;

    private static CallResult Finish(CallResult result, bool stopping) =>
        stopping && result is not (CallResult.Ok or CallResult.Stopped) ? new CallResult.Refused(RefusalKind.Stopping) : result;

    private string? RunningVersionOf(Guid instanceId) => runtimeRecords.Get(instanceId)?.Version;

    private async Task DisposeQuietlyAsync(IAsyncDisposable? disposable, Guid instanceId)
    {
        if (disposable is null)
            return;

        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing {Type} of plugin instance {InstanceId} after a failed start threw.",
                disposable.GetType().Name, instanceId);
        }
    }

    internal async Task StopAndDisposeUnpublishedPluginAsync(
        Guid instanceId, IReevePlugin plugin, CancellationToken cancellationToken)
    {
        var deadline = LifecycleDeadline();
        try
        {
            await CallPluginAsync(instanceId, nameof(IReevePlugin.StopAsync), deadline, cancellationToken, plugin.StopAsync).ConfigureAwait(false);
        }
        catch (PluginLifecycleOverrunException overrun)
        {
            logger.LogWarning(overrun, "Stopping an unpublished plugin instance {InstanceId} failed.", instanceId);
            DisposePluginOnceCallEnds(overrun.Abandoned, plugin, instanceId, stopAfterLateStart: false);
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stopping an unpublished plugin instance {InstanceId} failed.", instanceId);
        }
        await DisposePluginQuietlyAsync(plugin, instanceId, deadline).ConfigureAwait(false);
    }

    private DateTimeOffset LifecycleDeadline() => _timeProvider.GetUtcNow() + LifecycleCallBudget;

    private async Task DisposePluginQuietlyAsync(IReevePlugin? plugin, Guid instanceId, DateTimeOffset deadline)
    {
        if (plugin is null)
            return;
        try
        {
            await CallPluginAsync(instanceId, nameof(IReevePlugin.DisposeAsync), deadline, CancellationToken.None,
                _ => plugin.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing plugin instance {InstanceId} threw.", instanceId);
        }
    }

    private void DisposePluginOnceCallEnds(Task abandoned, IReevePlugin plugin, Guid instanceId, bool stopAfterLateStart)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
            abandonedCalls.Track(instanceId, PluginLifecycleCall.DisposeOnceEnded(abandoned, plugin,
                stopAfterLateStart ? plugin.StopAsync : null, _timeProvider, logger, $"plugin instance {instanceId}"));
    }

    private Task CallPluginAsync(
        Guid instanceId, string member, DateTimeOffset deadline, CancellationToken cancellationToken, Func<CancellationToken, Task> call)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
            return PluginLifecycleCall.RunAsync(call, member, deadline - _timeProvider.GetUtcNow(), cancellationToken,
                _timeProvider, logger, $"plugin instance {instanceId}", abandoned => abandonedCalls.Track(instanceId, abandoned));
    }

    private async Task<(Guid RepositoryId, PluginManifestPermissions Requested, bool Provisional)> ResolveRequestedAsync(
        PluginManifestPermissions builtInRequested, string pluginTypeId, CancellationToken cancellationToken, bool logFailure)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var resolved = await PluginRequestedPermissionsResolver
                .ResolveAsync(db, pluginTypeId, builtInRequested, cancellationToken)
                .ConfigureAwait(false);
            return (resolved.RepositoryId, resolved.Requested, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logFailure)
            {
                logger.LogWarning(ex,
                    "Could not resolve marketplace requested-set for '{PluginTypeId}'; starting with an empty grant.",
                    pluginTypeId);
            }
            return (Reeve.Domain.Entities.PluginGrant.BundledRepositoryId, PluginManifestPermissions.Empty, true);
        }
    }

    internal static PluginGrantSnapshot WithProvisionalResolver(
        PluginGrantSnapshot snapshot,
        bool provisional,
        Func<CancellationToken, Task<(Guid RepositoryId, PluginManifestPermissions Requested, bool Provisional)>> resolve)
    {
        if (!provisional)
            return snapshot;

        return snapshot with
        {
            ResolveProvisionalAsync = async ct =>
            {
                var resolved = await resolve(ct).ConfigureAwait(false);
                if (resolved.Provisional)
                    throw new InvalidOperationException("The requested permission identity is still unresolved.");
                return (resolved.RepositoryId, resolved.Requested);
            }
        };
    }

    private PluginAssemblyPathSelection ResolveAssemblyPathAndPin(string pluginTypeId)
    {
        var (pinned, readFailed) = ReadPinnedInstalledVersion(pluginTypeId);
        var selection = ResolveInstalledAssemblyPath(
            pluginRoots, pluginTypeId, pinned, logger, hostRuntime,
            PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(pluginsOptions.Value));
        var pin = string.IsNullOrWhiteSpace(pinned) ? null : pinned;
        if (selection is PluginInstalledAssemblyResolution.Refused refused)
            return new PluginAssemblyPathSelection.Refused(refused.Reason, pin);
        if (selection is PluginInstalledAssemblyResolution.Found found)
        {
            if (pin is not null)
                installedVersionByPath[found.Path] = pin;
            else
                installedVersionByPath.TryRemove(found.Path, out _);
            return new PluginAssemblyPathSelection.Resolved(found.Path, pin, readFailed);
        }
        return new PluginAssemblyPathSelection.Missing(readFailed);
    }


    private async Task AuditEntryRefusalAsync(
        Guid instanceId, string pluginTypeId, string code, int? requiredRuntimeMajor, CancellationToken cancellationToken)
    {
        if (!recoveryBackoff.IsNewRefusal(instanceId, $"load.rejected: {code} {requiredRuntimeMajor}"))
            return;
        using var scope = serviceScopeFactory.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await writer.WriteAsync(new AuditEntry(null, "plugin.load.rejected", "PluginInstance", instanceId,
            new { instanceId, pluginTypeId, reason = code, requiredRuntimeMajor }), cancellationToken);
    }

    private static (string Code, string Reason) DescribeEntryRefusal(Reeve.Application.Versioning.PluginEntry.Refused refusal) =>
        (refusal.Reason, refusal.Describe());

    internal string? ResolvePinnedInstalledVersion(string pluginTypeId) => ReadPinnedInstalledVersion(pluginTypeId).Pin;

    private (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var installations = db.PluginInstallations.AsNoTracking().ToList();

            return (Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(installations, pluginTypeId)
                ?.InstalledVersion, false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Part 1: could not resolve DB-pinned installed version for '{PluginTypeId}'; "
                + "falling back to newest-dir resolution.",
                pluginTypeId);
            return (null, true);
        }
    }

    internal static string ResolveReloadAssemblyPath(string? resolvedInstalledPath, string currentEntryPath)
        => string.IsNullOrEmpty(resolvedInstalledPath) ? currentEntryPath : resolvedInstalledPath;

    internal static PluginInstalledAssemblyResolution ResolveInstalledAssemblyPath(
        IReadOnlyList<string> pluginRoots, string pluginTypeId, string? targetVersion, ILogger logger,
        Reeve.Application.Versioning.IHostRuntimeVersion host, string? separateInstallRoot)
    {
        var hasTarget = !string.IsNullOrWhiteSpace(targetVersion);

        foreach (var pluginsPath in pluginRoots)
        {
            if (!Directory.Exists(pluginsPath))
                continue;

            var installedManifests = InstalledPluginManifest.ScanInstallRoot(pluginsPath, invalidManifestPath => logger.LogWarning(
                "Ignoring malformed plugin manifest at '{Path}' while resolving '{PluginTypeId}'.",
                invalidManifestPath, pluginTypeId));
            var candidates = installedManifests
                .Where(m => m.LoaderKind == PluginLoaderKind.Native
                    && m.PluginTypeId.Equals(pluginTypeId, StringComparison.OrdinalIgnoreCase))
                .Select(m => (Manifest: m, Entry: m.ResolveEntry(host).Entry))
                .Where(candidate => candidate.Entry is Reeve.Application.Versioning.PluginEntry.Refused
                    || (candidate.Entry is Reeve.Application.Versioning.PluginEntry.Resolved resolved
                        && IsManagedEntry(resolved.EntryPath, logger)))
                .ToList();
            var manifestDirectories = installedManifests.Select(m => Path.GetFullPath(m.DirectoryPath)).ToArray();

            var chosen = hasTarget
                ? candidates.FirstOrDefault(candidate =>
                    string.Equals(DirectorySegmentName(candidate.Manifest.DirectoryPath), targetVersion, StringComparison.Ordinal)
                    || string.Equals(candidate.Manifest.Version, targetVersion, StringComparison.Ordinal))
                : candidates
                    .OrderByDescending(candidate => candidate.Manifest.Version, Comparer<string?>.Create(PluginLoader.CompareInstalledVersions))
                    .ThenByDescending(candidate => candidate.Manifest.DirectoryPath, StringComparer.Ordinal)
                    .FirstOrDefault();
            if (chosen.Manifest is not null)
            {
                return chosen.Entry is Reeve.Application.Versioning.PluginEntry.Refused refusal
                    ? new PluginInstalledAssemblyResolution.Refused(refusal)
                    : new PluginInstalledAssemblyResolution.Found(((Reeve.Application.Versioning.PluginEntry.Resolved)chosen.Entry).EntryPath);
            }

            if (hasTarget)
                continue;

            var assemblyFile = InstalledPluginManifest.FindConventionAssemblies(pluginsPath, manifestDirectories, separateInstallRoot)
                .Where(file =>
                {
                    try
                    {
                        var assemblyName = System.Reflection.AssemblyName.GetAssemblyName(file)?.Name ?? "";
                        return assemblyName.Equals($"Reeve.Plugins.{ConvertSlugToPascalCase(pluginTypeId)}",
                            StringComparison.OrdinalIgnoreCase);
                    }
                    catch { return false; }
                })
                .FirstOrDefault();
            if (assemblyFile is not null)
                return new PluginInstalledAssemblyResolution.Found(assemblyFile);
        }

        if (hasTarget)
            logger.LogWarning(
                "Part 1: pinned installed version '{TargetVersion}' for plugin '{PluginTypeId}' matched no on-disk install directory in any plugin root; the current assembly remains selected.",
                targetVersion, pluginTypeId);
        return new PluginInstalledAssemblyResolution.Missing();
    }

    private static bool IsManagedEntry(string entryPath, ILogger logger)
    {
        if (!File.Exists(entryPath)) return false;
        if (PluginAssemblyValidator.IsManagedAssembly(entryPath, out var invalidReason)) return true;
        logger.LogWarning("Entry DLL '{Path}' is not a valid .NET assembly ({Reason}); skipping.", entryPath, invalidReason);
        return false;
    }

    private static string DirectorySegmentName(string directoryPath)
        => Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    private static string ConvertSlugToPascalCase(string slug)
    {
        var segments = slug.Split('-').Where(s => s.Length > 0).ToList();
        if (segments.Count == 0)
        {
            throw new ArgumentException($"Invalid plugin type slug: '{slug}'");
        }
        return string.Concat(segments.Select(s => char.ToUpper(s[0]) + s.Substring(1)));
    }

    private async Task<(IPluginFactory? Factory, PluginLoadContext? LoadContext, bool Allocated)> ObtainFactoryAsync(
        Guid instanceId, string pluginTypeId, string assemblyPath, string? pin, PluginLoadContext? existingLoadContext,
        CancellationToken cancellationToken)
    {
        if (RunsInPool(pluginTypeId, assemblyPath))
        {
            var pooled = await ResolvePooledFactoryAsync(pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
            return (pooled, null, false);
        }

        if (string.IsNullOrEmpty(assemblyPath))
            return (null, existingLoadContext, false);

        var allocated = existingLoadContext is null
            ? new PluginLoadContext(assemblyPath, $"Plugin.{pluginTypeId}.{instanceId:N}")
            : null;
        var loadContext = existingLoadContext ?? allocated!;
        try
        {
            var loaded = LoadFactoryAndFailure(assemblyPath, loadContext, pluginTypeId);
            if (loaded.Factory is null)
            {
                logger.LogError("Failed to load plugin factory for '{PluginTypeId}' from assembly {AssemblyPath} in isolated context; isolation will be degraded. Falling back to registry factory.",
                    pluginTypeId, assemblyPath);
                if (loaded.Failure is { } failure)
                {
                    runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId),
                        failure.JudgesArtifact ? pin : null, failure.Reason);
                }
            }

            return (loaded.Factory, loadContext, allocated is not null);
        }
        catch
        {
            allocated?.Unload();
            throw;
        }
    }

    internal bool RunsInPool(string pluginTypeId, string assemblyPath) =>
        pooledTypes is not null && !string.IsNullOrEmpty(assemblyPath) && pooledTypes.RunsInPool(pluginTypeId);

    private async Task<IPluginFactory> ResolvePooledFactoryAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        try
        {
            return await pooledTypes!.ResolveAsync(pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException exception)
        {
            var wording = exception.Code == Reeve.Infrastructure.Plugins.Pools.Pooled.PooledCallFailures.PoolNotRunningCode
                ? $"The plugin type '{pluginTypeId}' cannot start while the default pool is not running ({exception.Code}): {exception.Message}"
                : $"The plugin type '{pluginTypeId}' cannot run in the pool ({exception.Code}): {exception.Message}";
            throw new InvalidOperationException(wording, exception);
        }
    }

    private IPluginFactory? LoadFactoryFromAssemblyInContext(string assemblyPath, PluginLoadContext context, string pluginTypeId)
        => LoadFactoryAndFailure(assemblyPath, context, pluginTypeId).Factory;

    private sealed record FactoryLoadFailure(string Reason, bool JudgesArtifact);

    private readonly record struct FactoryLoad(IPluginFactory? Factory, FactoryLoadFailure? Failure);

    private FactoryLoad LoadFactoryAndFailure(string assemblyPath, PluginLoadContext context, string pluginTypeId)
    {
        if (string.IsNullOrEmpty(assemblyPath) || !File.Exists(assemblyPath))
        {
            return default;
        }

        Assembly assembly;
        try
        {
            assembly = context.LoadFromAssemblyPath(assemblyPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load plugin factory from assembly {AssemblyPath} in isolated context", assemblyPath);
            return new FactoryLoad(null, new FactoryLoadFailure(
                $"the assembly could not be loaded: {ex.Message}", JudgesArtifact: !IsReadFailure(ex)));
        }

        try
        {
            var scan = PluginFactoryDiscovery.ScanAssembly(assembly, assemblyPath, logger);
            var factories = scan.Factories;

            if (factories.Count == 0)
            {
                logger.LogWarning(
                    "No IPluginFactory implementation found in assembly {AssemblyPath}; instance of plugin type "
                    + "'{PluginTypeId}' cannot start. The installed artifact exports neither an IPluginRegistration "
                    + "nor an activatable IPluginFactory.",
                    assemblyPath, pluginTypeId);
                return new FactoryLoad(null, new FactoryLoadFailure(
                    scan.RegistrationFailures.Count == 0
                        ? "the assembly exports no plugin factory"
                        : string.Join("; ", scan.RegistrationFailures),
                    JudgesArtifact: true));
            }

            var selected = factories.FirstOrDefault(
                f => string.Equals(f.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
                ?? factories[0];

            if (factories.Count > 1)
            {
                logger.LogWarning("Assembly {AssemblyPath} exposes {Count} plugin factories via IPluginRegistration; selected '{PluginTypeId}'.",
                    assemblyPath, factories.Count, selected.PluginTypeId);
            }

            logger.LogInformation("Loaded plugin factory {PluginTypeId} from isolated ALC context ({AssemblyPath})",
                selected.PluginTypeId, assemblyPath);
            return new FactoryLoad(selected, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load plugin factory from assembly {AssemblyPath} in isolated context", assemblyPath);
            return new FactoryLoad(null, new FactoryLoadFailure(ex.Message, JudgesArtifact: true));
        }
    }

    private static string PreflightReason(PreflightValidationFailure failure) =>
        $"{failure.Code}: {string.Join("; ", failure.Details)}";

    internal static string? PreflightDetailsOf(CallResult.Failed failed, string code) =>
        failed.Reason.StartsWith(code + ": ", StringComparison.Ordinal) ? failed.Reason[(code.Length + 2)..] : null;

    internal static bool IsReadFailure(Exception ex) =>
        ex is UnauthorizedAccessException or (IOException and not FileLoadException);

    public async Task StopInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            Deliver(LaneAnswers.ForOwnCancel(LaneRequestKind.Stop, LaneRole.OwnerThrowing, IsStopping), cancellationToken);
            return;
        }
        Deliver(LaneAnswers.Answer(await RequestStop(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerThrowing), cancellationToken);
    }

    public async Task<CallResult> StopInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? LaneAnswers.ForOwnCancel(LaneRequestKind.Stop, LaneRole.OwnerResult, IsStopping).Result
            : LaneAnswers.Answer(await RequestStop(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerResult).Result;

    public async Task<CallResult> RestartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? LaneAnswers.ForOwnCancel(LaneRequestKind.Restart, LaneRole.OwnerResult, IsStopping).Result
            : LaneAnswers.Answer(await RequestRestart(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerResult).Result;

    public async Task RestartInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            Deliver(LaneAnswers.ForOwnCancel(LaneRequestKind.Restart, LaneRole.OwnerThrowing, IsStopping), cancellationToken);
            return;
        }
        Deliver(LaneAnswers.Answer(await RequestRestart(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerThrowing), cancellationToken);
    }

    private async Task<CallExit> RestartBodyAsync(Guid instanceId, InstanceLane lane, LaneOperation op)
    {
        var cancellationToken = op.StopToken;
        IAsyncDisposable guarded;
        try
        {
            guarded = await (reloadGuard ?? IPluginReloadGuard.None)
                .BeginAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException ex)
        {
            var refusalDetached = op.TakeDetached();
            if (refusalDetached is not null)
                await StopCoreAsync(instanceId, refusalDetached, cancellationToken).ConfigureAwait(false);
            return new CallExit(new CallResult.Refused(ex.Kind), ExceptionDispatchInfo.Capture(ex));
        }
        await using var guard = guarded;
        var detached = op.TakeDetached();
        var stopped = detached is null
            ? new CallExit(new CallResult.Stopped(), null)
            : await StopCoreAsync(instanceId, detached, cancellationToken, preserveStandingFault: true).ConfigureAwait(false);
        if (detached is null)
            secretWaits.Clear(instanceId);
        if (stopped.Result is CallResult.FailedToStop)
            faultedPlugins.TryRemove(instanceId, out _);
        if (stopped.Failure is not null)
            return stopped;
        if (!op.MayStart)
            return CallExit.Abandon();
        return await StartInstanceInternalAsync(instanceId, null, lane, op).ConfigureAwait(false);
    }

    public async ValueTask<IAsyncDisposable> BeginSwapAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
    {
        var guard = reloadGuard ?? IPluginReloadGuard.None;
        var held = new List<IAsyncDisposable>(instanceIds.Count);
        try
        {
            foreach (var instanceId in instanceIds)
            {
                held.Add(await guard.BeginAsync(instanceId, cancellationToken).ConfigureAwait(false));
            }
        }
        catch
        {
            try
            {
                await new SwapBracket(held).DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            throw;
        }

        return new SwapBracket(held);
    }

    private sealed class SwapBracket(List<IAsyncDisposable> held) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            List<Exception>? failures = null;
            foreach (var bracket in held)
            {
                try
                {
                    await bracket.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }

            if (failures is not null)
            {
                throw new AggregateException(failures);
            }
        }
    }

    private async Task<CallExit> StopCoreAsync(Guid instanceId, RunningEntry? detached, CancellationToken cancellationToken, bool unloadContext = true, bool preserveStandingFault = false)
    {
        recoveryBackoff.Reset(instanceId);
        if (!preserveStandingFault)
            faultedPlugins.TryRemove(instanceId, out _);
        secretWaits.Clear(instanceId);
        if (detached is not { } entry)
        {
            await RetireWorkloadIngestionAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
            if (runtimeRecords.Get(instanceId) is { Status: not InstanceStatus.Stopped } record)
                runtimeRecords.SetFinal(instanceId, record.PluginTypeId, record.Version, InstanceStatus.Stopped);
            runtimeRecords.NoteStopCompleted(instanceId);
            return new CallExit(new CallResult.Stopped(), null);
        }

        var version = RunningVersionOf(instanceId);
        runtimeRecords.SetFinal(instanceId, entry.PluginTypeId, version, InstanceStatus.Stopped);
        CallResult result = new CallResult.Stopped();
        ExceptionDispatchInfo? error = null;

        var deadline = LifecycleDeadline();
        Task? abandonedStop = null;
        try
        {
            await CallPluginAsync(instanceId, nameof(IReevePlugin.StopAsync), deadline, cancellationToken, entry.Plugin.StopAsync)
                .ConfigureAwait(false);
            logger.LogInformation("Plugin instance {InstanceId} stopped.", instanceId);
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Stopping plugin instance {InstanceId} was cancelled.", instanceId);
            result = CancellationResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error stopping plugin instance {InstanceId}.", instanceId);
            result = FailedToStop(instanceId, entry.PluginTypeId, version, ex.Message);
            abandonedStop = (ex as PluginLifecycleOverrunException)?.Abandoned;
        }

        try
        {
            if (abandonedStop is not null)
                DisposePluginOnceCallEnds(abandonedStop, entry.Plugin, instanceId, stopAfterLateStart: false);
            else
                await CallPluginAsync(instanceId, nameof(IReevePlugin.DisposeAsync), deadline, CancellationToken.None,
                    _ => entry.Plugin.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing plugin instance {InstanceId} threw.", instanceId);
            error = ExceptionDispatchInfo.Capture(ex);
            if (result is not CallResult.FailedToStop)
                result = FailedToStop(instanceId, entry.PluginTypeId, version, ex.Message);
        }

        try
        {
            await entry.EventSink.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing the event sink of plugin instance {InstanceId} threw.", instanceId);
            error ??= ExceptionDispatchInfo.Capture(ex);
            if (result is not CallResult.FailedToStop)
                result = FailedToStop(instanceId, entry.PluginTypeId, null, ex.Message);
        }

        if (entry.HostServices is IAsyncDisposable hostServicesDisposable)
            await DisposeQuietlyAsync(hostServicesDisposable, instanceId).ConfigureAwait(false);
        await RetireWorkloadIngestionAsync(instanceId).ConfigureAwait(false);
        runtimeRecords.NoteStopCompleted(instanceId);

        if (unloadContext && entry.LoadContext is { } stoppedContext)
        {
            try
            {
                var weak = new WeakReference(stoppedContext);
                stoppedContext.Unload();
                UnloadRecheck.Schedule(weak, $"instance {instanceId}", logger, StoppingToken,
                    timeProvider: _timeProvider, version: version ?? "unknown", pluginType: entry.PluginTypeId, kind: "instance");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unloading the context of plugin instance {InstanceId} failed.", instanceId);
            }
        }

        ReleaseFrameworkTypes(instanceId, entry.Factory, "stopped");

        return new CallExit(result, error);
    }

    private void UnloadAfterFailedStart(PluginLoadContext? allocated, Guid instanceId, IPluginFactory? factory)
    {
        allocated?.Unload();
        ReleaseFrameworkTypes(instanceId, factory, "failed to start");
    }

    private void ReleaseFrameworkTypes(Guid instanceId, IPluginFactory? factory, string outcome)
    {
        if (factory is Wasm.WasmPluginFactoryProxy)
            return;

        try { FrameworkTypeCaches.Release(logger); }
        catch (Exception ex) { logger.LogWarning(ex, "Releasing plugin framework types after instance {InstanceId} {Outcome} failed.", instanceId, outcome); }
    }

    private CallResult FailedToStop(Guid instanceId, string pluginTypeId, string? version, string reason)
    {
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), version, reason);
        return new CallResult.FailedToStop(reason, version);
    }

    private async ValueTask RetireWorkloadIngestionAsync(Guid instanceId, bool blockFutureResolutions = true)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.RetirePluginInstanceAsync(instanceId, blockFutureResolutions).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Retiring workload ingestion for plugin instance {InstanceId} failed.", instanceId);
        }
    }

    private async ValueTask ForgetWorkloadIngestionAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.ForgetPluginInstanceAsync(instanceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Forgetting workload ingestion for removed plugin instance {InstanceId} failed.", instanceId);
        }
    }

    private async ValueTask ActivateWorkloadIngestionAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var ingestion = scope.ServiceProvider.GetService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDeviceIngestionResolver>();
            if (ingestion is not null)
                await ingestion.ActivatePluginInstanceAsync(instanceId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Activating workload ingestion for plugin instance {InstanceId} failed.", instanceId);
        }
    }

    private async Task RequestSessionResyncAsync(Guid instanceId)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Reeve.Application.Workloads.IWorkloadSessionResyncRequester>()
                .RequestResyncAsync(instanceId, StoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (StoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Asking the sessions of plugin instance {InstanceId} to resend their state failed.", instanceId);
        }
    }

    public async Task ReloadPluginInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            Deliver(LaneAnswers.ForOwnCancel(LaneRequestKind.Reload, LaneRole.OwnerThrowing, IsStopping), cancellationToken);
            return;
        }
        Deliver(LaneAnswers.Answer(await RequestReload(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerThrowing), cancellationToken);
    }

    public async Task<CallResult> ReloadPluginInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? LaneAnswers.ForOwnCancel(LaneRequestKind.Reload, LaneRole.OwnerResult, IsStopping).Result
            : LaneAnswers.Answer(await RequestReload(instanceId, cancellationToken).ConfigureAwait(false), LaneRole.OwnerResult).Result;

    private async Task<CallExit> ReloadPluginInstanceCoreAsync(Guid instanceId, InstanceLane lane, LaneOperation op)
    {
        var cancellationToken = op.StartToken;
        if (!op.MayStart)
            return CallExit.Abandon();
        if (PeekRunning(instanceId) is not { } running)
        {
            return new CallExit(
                new CallResult.Gone(), ExceptionDispatchInfo.Capture(new PluginInstanceNotRunningException(instanceId)));
        }

        try
        {
            return await ReloadRunningInstanceAsync(instanceId, running.PluginTypeId, running.AssemblyPath, lane, op).ConfigureAwait(false);
        }
        catch (Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} was not reloaded: {Reason}.", instanceId, ex.Message);
            return new CallExit(new CallResult.Refused(ex.Kind), ExceptionDispatchInfo.Capture(ex));
        }
        catch (Exception ex)
        {
            if (IsCallerCancellation(ex, op.StopToken) || IsCallerCancellation(ex, op.StartToken))
            {
                logger.LogInformation("Reload of plugin instance {InstanceId} was cancelled.", instanceId);
                return CallExit.Abandon();
            }

            logger.LogError(ex, "Failed to reload plugin instance {InstanceId}.", instanceId);
            return new CallExit(new CallResult.Failed(ex.Message, null), ExceptionDispatchInfo.Capture(ex));
        }
    }

    private (string PluginTypeId, string AssemblyPath)? PeekRunning(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? (entry.PluginTypeId, entry.AssemblyPath) : null;

    private async Task<CallExit> ReloadRunningInstanceAsync(
        Guid instanceId, string pluginTypeId, string runningAssemblyPath, InstanceLane lane, LaneOperation op)
    {
        var cancellationToken = op.StartToken;
        await using var guarded = await (reloadGuard ?? IPluginReloadGuard.None)
            .BeginAsync(instanceId, op.StopToken).ConfigureAwait(false);

        logger.LogInformation("Starting reload of plugin instance {InstanceId}.", instanceId);

        var oldVersion = RunningVersionOf(instanceId);
        var target = ResolveAssemblyPathAndPin(pluginTypeId);
        if (target is PluginAssemblyPathSelection.Refused refused)
        {
            var (code, reason) = DescribeEntryRefusal(refused.Reason);
            await AuditEntryRefusalAsync(instanceId, pluginTypeId, code, refused.Reason.RequiredRuntimeMajor, cancellationToken);
            runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), refused.Pin, code);
            if (refused.Reason.UpgradeHostCures)
                MarkHostUpgradeRequired(instanceId, reason);
            return new CallExit(new CallResult.Failed(reason, refused.Pin), null);
        }
        var targetEntry = target as PluginAssemblyPathSelection.Resolved;
        var pinReadFailed = targetEntry?.PinReadFailed
            ?? ((PluginAssemblyPathSelection.Missing)target).PinReadFailed;
        if (pinReadFailed)
        {
            runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), null,
                "the installed version could not be read; the newest version on disk was used");
        }

        var assemblyPath = targetEntry?.Path ?? runningAssemblyPath;
        string? targetVersion = installedVersionByPath.TryGetValue(assemblyPath, out var pinned) ? pinned : null;

        if (!string.IsNullOrEmpty(assemblyPath))
        {
            var manifest = await ResolvePreflightManifestAsync(pluginTypeId, targetVersion, cancellationToken);
            var hostVersion = HostVersion.Current;
            var result = await preflightValidator.ValidateAsync(assemblyPath, manifest, hostVersion, cancellationToken);
            if (result is PreflightValidationResult.Failure failed)
            {
                logger.LogWarning(
                    "Pre-flight rejected reload of {InstanceId} ({PluginTypeId}) — {Code}: {Details}",
                    instanceId, pluginTypeId, failed.Reason.Code, string.Join("; ", failed.Reason.Details));
                using (var auditScope = serviceScopeFactory.CreateScope())
                {
                    var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await auditWriter.WriteAsync(new AuditEntry(
                        null,
                        "plugin.preflight.failed",
                        "PluginInstance",
                        instanceId,
                        new
                        {
                            instanceId,
                            pluginTypeId,
                            assemblyPath,
                            code = failed.Reason.Code,
                            details = failed.Reason.Details,
                        }), cancellationToken);
                }

                var judged = failed.Reason.Code == PreflightValidationFailure.Codes.AssemblyMissing ? null : targetVersion;
                var reason = PreflightReason(failed.Reason);
                runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), judged, reason);
                return new CallExit(
                    new CallResult.Failed(reason, judged),
                    ExceptionDispatchInfo.Capture(new PluginPreflightException(instanceId, failed.Reason)));
            }
        }

        CallExit started;
        byte[]? drainedState;
        PluginLoadContext? newLoadContext = null;
        {
            var swap = await StopForReloadAsync(instanceId, pluginTypeId, oldVersion, lane, op).ConfigureAwait(false);
            if (swap.Exit is { } failedExit)
                return failedExit;

            drainedState = swap.DrainedState;
            if (swap.Unloaded is { } weakRef)
            {
                var waitStarted = _timeProvider.GetTimestamp();

                while (weakRef.IsAlive && _timeProvider.GetElapsedTime(waitStarted) < UnloadWait)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    await Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, cancellationToken);
                }

                var waited = _timeProvider.GetElapsedTime(waitStarted);
                if (weakRef.IsAlive)
                    logger.LogDebug("Plugin ALC unload wait ended for instance {InstanceId}. Collected: False", instanceId);
                else
                    logger.LogInformation("Unloaded plugin ALC {InstanceId} in {ElapsedMs}ms. Collected: True",
                        instanceId, (long)waited.TotalMilliseconds);
                if (weakRef.IsAlive)
                {
                    UnloadRecheck.Schedule(weakRef, $"instance {instanceId}", logger, StoppingToken,
                        timeProvider: _timeProvider, version: oldVersion ?? "unknown", pluginType: pluginTypeId, kind: "instance");
                }
            }
            else
            {
                logger.LogInformation("Plugin instance {InstanceId} had no isolated ALC; reloading without an unload wait.", instanceId);
            }

            if (!string.IsNullOrEmpty(assemblyPath) && !RunsInPool(pluginTypeId, assemblyPath))
            {
                newLoadContext = new PluginLoadContext(assemblyPath, $"Plugin.{pluginTypeId}.{instanceId:N}");
            }

            started = await StartInstanceInternalAsync(instanceId, newLoadContext, lane, op);
        }
        if (started.Result is not CallResult.Ok ok)
        {
            newLoadContext?.Unload();
            return started;
        }

        if (drainedState is not null
            && runningPlugins.TryGetValue(instanceId, out var freshEntry)
            && PluginCapabilities.Of<IPluginDrainable>(freshEntry.Plugin) is { } drainableFresh)
        {
            Exception? restoreFailure = null;
            try
            {
                await drainableFresh.RestoreStateAsync(drainedState, cancellationToken);
            }
            catch (Exception restoreEx)
            {
                restoreFailure = restoreEx;
                logger.LogWarning(restoreEx, "Drain RestoreStateAsync threw for {InstanceId}; continuing without restored state.", instanceId);
                if (!IsCallerCancellation(restoreEx, cancellationToken))
                {
                    runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), ok.Version,
                        $"restoring the drained state failed: {restoreEx.Message}");
                }
            }

            await TryWriteAuditAsync(restoreFailure is null
                ? new AuditEntry(null, "plugin.drain.succeeded", "PluginInstance", instanceId,
                    new { instanceId, pluginTypeId, bytes = drainedState.Length })
                : new AuditEntry(null, "plugin.drain.failed", "PluginInstance", instanceId,
                    new { instanceId, pluginTypeId, reason = "restore_exception", exceptionType = restoreFailure.GetType().Name }),
                cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation("Plugin instance {InstanceId} reloaded successfully.", instanceId);
        return new CallExit(ok, null);
    }

    private async Task<ReloadSwap> StopForReloadAsync(
        Guid instanceId, string pluginTypeId, string? oldVersion, InstanceLane lane, LaneOperation op)
    {
        var stopToken = op.StopToken;
        byte[]? drainedState = null;
        if (runningPlugins.TryGetValue(instanceId, out var running) && PluginCapabilities.Of<IPluginDrainable>(running.Plugin) is { } drainableRunning)
        {
            drainedState = await TryCaptureDrainStateAsync(instanceId, pluginTypeId, oldVersion, drainableRunning, stopToken);
        }

        PluginLoadContext? loadContext;
        RunningEntry? detached;
        lock (lane.Gate)
        {
            if (!op.MayPublish)
                return new ReloadSwap(CallExit.Abandon(), null, null);
            detached = Detach(instanceId);
            op.Detached = detached;
            loadContext = detached?.LoadContext;
        }
        var stopped = await StopCoreAsync(instanceId, op.TakeDetached(), stopToken, unloadContext: false);
        if (stopped.Failure is not null)
        {
            var failedStop = stopped.Result is CallResult.FailedToStop f ? new CallResult.Failed(f.Reason, f.Version) : stopped.Result;
            return new ReloadSwap(new CallExit(failedStop, stopped.Failure), null, null);
        }

        if (stopped.Result is CallResult.Cancelled or CallResult.Refused)
        {
            return new ReloadSwap(CallExit.Abandon(), null, null);
        }

        if (loadContext is null)
            return new ReloadSwap(null, drainedState, null);

        var weakRef = new WeakReference(loadContext, trackResurrection: false);
        loadContext.Unload();
        return new ReloadSwap(null, drainedState, weakRef);
    }

    private readonly record struct ReloadSwap(CallExit? Exit, byte[]? DrainedState, WeakReference? Unloaded);

    private async Task TryWriteAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            using var auditScope = serviceScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Writing the {Action} audit entry for {InstanceId} failed.", entry.Action, entry.EntityId);
        }
    }

    private async Task<byte[]?> TryCaptureDrainStateAsync(
        Guid instanceId,
        string pluginTypeId,
        string? runningVersion,
        IPluginDrainable drainable,
        CancellationToken cancellationToken)
    {
        using var captureCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        captureCts.CancelAfter(DrainCaptureBudget);
        try
        {
            var captureTask = drainable.CaptureStateAsync(captureCts.Token);
            var delayTask = Task.Delay(DrainCaptureBudget, cancellationToken);
            var winner = await Task.WhenAny(captureTask, delayTask);
            cancellationToken.ThrowIfCancellationRequested();
            if (winner != captureTask)
            {
                RecordDrainOccurrence(instanceId, pluginTypeId, runningVersion, "drain capture exceeded its budget");
                logger.LogWarning(
                    "Drain CaptureStateAsync exceeded {Budget}s for {InstanceId} ({PluginTypeId}); reload will proceed without drain.",
                    DrainCaptureBudget.TotalSeconds, instanceId, pluginTypeId);
                using (var auditScope = serviceScopeFactory.CreateScope())
                {
                    var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await auditWriter.WriteAsync(new AuditEntry(
                        null,
                        "plugin.drain.failed",
                        "PluginInstance",
                        instanceId,
                        new { instanceId, pluginTypeId, reason = "timeout", budgetSeconds = DrainCaptureBudget.TotalSeconds }), cancellationToken);
                }
                _ = captureTask.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        logger.LogWarning(t.Exception?.GetBaseException(),
                            "Abandoned drain capture for {InstanceId} eventually faulted.", instanceId);
                    }
                }, TaskScheduler.Default);
                return null;
            }
            return await captureTask;
        }
        catch (OperationCanceledException) when (captureCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Drain CaptureStateAsync observed cooperative cancellation for {InstanceId}.", instanceId);
            RecordDrainOccurrence(instanceId, pluginTypeId, runningVersion, "drain capture exceeded its budget");
            using var auditScope = serviceScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(new AuditEntry(
                null,
                "plugin.drain.failed",
                "PluginInstance",
                instanceId,
                new { instanceId, pluginTypeId, reason = "timeout", budgetSeconds = DrainCaptureBudget.TotalSeconds }), cancellationToken);
            return null;
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Drain CaptureStateAsync threw for {InstanceId}; reload will proceed without drain.", instanceId);
            RecordDrainOccurrence(instanceId, pluginTypeId, runningVersion, $"drain capture threw: {ex.Message}");
            using var auditScope = serviceScopeFactory.CreateScope();
            var auditWriter = auditScope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(new AuditEntry(
                null,
                "plugin.drain.failed",
                "PluginInstance",
                instanceId,
                new { instanceId, pluginTypeId, reason = "exception", exceptionType = ex.GetType().Name }), cancellationToken);
            return null;
        }
    }

    private void RecordDrainOccurrence(Guid instanceId, string pluginTypeId, string? runningVersion, string reason) =>
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), runningVersion, reason);

    private async Task<PreflightManifest> ResolvePreflightManifestAsync(
        string pluginTypeId, string? targetVersion, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var releaseManifestJson = await InstalledManifestJsonAsync(db, pluginTypeId, targetVersion, cancellationToken);
            if (releaseManifestJson is null)
            {
                var pluginTypeProbe = System.Text.Json.JsonSerializer.Serialize(new { pluginTypeId });
                var matchingReleases = await db.PluginRepositoryReleases
                    .AsNoTracking()
                    .Where(r => EF.Functions.JsonContains(r.ManifestJson, pluginTypeProbe))
                    .ToListAsync(cancellationToken);
                releaseManifestJson = JudgedRelease(
                    PluginReleaseOrdering.OrderBySemverDesc(matchingReleases), targetVersion)?.ManifestJson;
            }
            if (string.IsNullOrEmpty(releaseManifestJson))
            {
                return new PreflightManifest(pluginTypeId, Array.Empty<string>(), MinBackendVersion: null);
            }
            using var doc = System.Text.Json.JsonDocument.Parse(releaseManifestJson);
            var root = doc.RootElement;
            string id = pluginTypeId;
            string? min = null;
            var caps = new List<string>();
            if (root.TryGetProperty("pluginTypeId", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                id = idEl.GetString() ?? pluginTypeId;
            min = Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(releaseManifestJson)
                .Compatibility.MinInclusive?.ToString();
            if (root.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var c in capsEl.EnumerateArray())
                {
                    if (c.ValueKind == System.Text.Json.JsonValueKind.String) caps.Add(c.GetString() ?? "");
                }
            }
            return new PreflightManifest(id, caps, min);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not resolve manifest for plugin type {PluginTypeId}; pre-flight will only enforce factory presence.", pluginTypeId);
            return new PreflightManifest(pluginTypeId, Array.Empty<string>(), MinBackendVersion: null);
        }
    }

    private async Task<(CompatibilityRange Range, string? JudgedVersion)> ResolvePluginCompatibilityAsync(
        string pluginTypeId, string? pin, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            if (await InstalledManifestJsonAsync(db, pluginTypeId, pin, cancellationToken) is { } installedManifest)
            {
                return (Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(installedManifest).Compatibility, pin);
            }

            var pluginTypeProbe = System.Text.Json.JsonSerializer.Serialize(new { pluginTypeId });
            var matchingReleases = await db.PluginRepositoryReleases
                .AsNoTracking()
                .Where(r => EF.Functions.JsonContains(r.ManifestJson, pluginTypeProbe))
                .ToListAsync(cancellationToken);
            var candidates = PluginReleaseOrdering.OrderBySemverDesc(matchingReleases)
                .Where(r => ManifestDeclaresPluginType(r.ManifestJson, pluginTypeId))
                .Take(50)
                .ToList();
            var judged = JudgedRelease(candidates, pin);

            return judged is null
                ? (new CompatibilityRange(null, null), null)
                : (Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(judged.ManifestJson).Compatibility,
                    AttributedVersion(judged, pin));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not resolve compatibility for plugin type {PluginTypeId}; treating as unconstrained.", pluginTypeId);
            return (new CompatibilityRange(null, null), null);
        }
    }

    private static async Task<string?> InstalledManifestJsonAsync(
        ReeveDbContext db, string pluginTypeId, string? version, CancellationToken cancellationToken)
        => InstalledSnapshotFor(
            Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
                await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId),
            version);

    internal static string? InstalledSnapshotFor(Reeve.Domain.Entities.PluginInstallation? installation, string? version)
        => installation is not null
            && !string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
            && string.Equals(installation.InstalledVersion, version?.Trim(), StringComparison.Ordinal)
                ? installation.ArtifactManifestJson
                : null;

    internal static Reeve.Domain.Entities.PluginRepositoryRelease? JudgedRelease(
        IReadOnlyList<Reeve.Domain.Entities.PluginRepositoryRelease> newestFirst, string? pin) =>
        newestFirst.FirstOrDefault(r => string.Equals(r.Version, pin, StringComparison.Ordinal))
        ?? newestFirst.FirstOrDefault();

    internal static string? AttributedVersion(Reeve.Domain.Entities.PluginRepositoryRelease judged, string? pin) =>
        string.Equals(judged.Version, pin, StringComparison.Ordinal) ? pin : null;

    private static bool ManifestDeclaresPluginType(string manifestJson, string pluginTypeId)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "pluginTypeId", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return string.Equals(prop.Value.GetString(), pluginTypeId, StringComparison.Ordinal);
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return false;
    }

    private bool Admitted(Reeve.Infrastructure.Plugins.Cluster.IPluginDispatchView view, Guid instanceId, string pluginTypeId)
    {
        long? running = instanceRevisions.TryGetValue(instanceId, out var revision) ? revision.ConfigRevision : null;
        if (!view.Admits(instanceId, pluginTypeId, running))
            return false;
        return !instanceGrantSnapshots.TryGetValue(instanceId, out var held) || held.IsProvisional
            || view.GrantIsCurrent(held.RepositoryId, held.PluginTypeId, held, GrantAgrees);
    }

    private static readonly Func<PluginGrantSnapshot, (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?, bool> GrantAgrees =
        static (held, stored) => PluginEffectiveGrant.Resolve(held.RepositoryId, held.Requested, stored).Matches(held.Effective);

    private bool TryGetAdmitted(Guid instanceId, out RunningEntry entry)
    {
        if (runningPlugins.TryGetValue(instanceId, out entry))
        {
            using var view = generationGuard.OpenDispatch();
            if (Admitted(view, instanceId, entry.PluginTypeId))
                return true;
        }

        entry = default;
        return false;
    }

    private bool TryGetDispatchable(Guid instanceId, out IReevePlugin plugin, out string pluginTypeId)
    {
        if (eligibility.IsEligible && TryGetAdmitted(instanceId, out var entry))
        {
            plugin = entry.Plugin;
            pluginTypeId = entry.PluginTypeId;
            return true;
        }

        plugin = null!;
        pluginTypeId = string.Empty;
        return false;
    }

    public IInputPlugin? GetInputPlugin(Guid instanceId)
    {
        if (TryGetDispatchable(instanceId, out var plugin, out var pluginTypeId))
        {
            var isInput = PluginCapabilities.Has<IInputPlugin>(plugin);
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var interfaces = string.Join(", ", plugin.GetType().GetInterfaces().Select(i => i.FullName));
                logger.LogDebug("Checking if plugin {InstanceId} ({PluginTypeId}) is IInputPlugin. Result: {IsInput}. Type: {Type}. Interfaces: {Interfaces}",
                    instanceId, pluginTypeId, isInput, plugin.GetType().FullName, interfaces);
            }
            return PluginCapabilities.Of<IInputPlugin>(plugin);
        }
        return null;
    }

    public IDeviceEventSink? GetDeviceEventSink(Guid instanceId)
        => TryGetAdmitted(instanceId, out var entry) ? entry.EventSink : null;

    public bool IsInstanceRunning(Guid instanceId) => runningPlugins.ContainsKey(instanceId);

    internal Task AbandonedCallsSettled(Guid instanceId) => abandonedCalls.Settled(instanceId);

    public IOutputPlugin? GetOutputPlugin(Guid instanceId) =>
        TryGetDispatchable(instanceId, out var plugin, out _) ? PluginCapabilities.Of<IOutputPlugin>(plugin) : null;

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() => OutputPluginsOfType(null);

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPluginsOf(string pluginTypeId) =>
        OutputPluginsOfType(pluginTypeId);

    private List<(Guid InstanceId, IOutputPlugin Plugin)> OutputPluginsOfType(string? pluginTypeId)
    {
        if (!eligibility.IsEligible)
            return [];
        using var view = generationGuard.OpenDispatch();
        return runningPlugins
            .Where(e => (pluginTypeId is null || string.Equals(e.Value.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
                && Admitted(view, e.Key, e.Value.PluginTypeId))
            .Select(e => (InstanceId: e.Key, Plugin: PluginCapabilities.Of<IOutputPlugin>(e.Value.Plugin)))
            .Where(e => e.Plugin is not null)
            .Select(e => (e.InstanceId, e.Plugin!))
            .ToList();
    }

    public IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances()
    {
        if (!eligibility.IsEligible)
            return [];
        using var view = generationGuard.OpenDispatch();
        return runningPlugins
            .Select(e => (InstanceId: e.Key, e.Value.PluginTypeId, Handler: PluginCapabilities.Of<IPeerCallHandler>(e.Value.Plugin)))
            .Where(e => e.Handler is { ExposesPeerCalls: true } && Admitted(view, e.InstanceId, e.PluginTypeId))
            .Select(e => (e.InstanceId, e.PluginTypeId, e.Handler!))
            .ToList();
    }

    public IReadOnlyCollection<IDiscoveryProvider> GetDiscoveryProviders()
    {
        if (!eligibility.IsEligible)
            return [];
        using var view = generationGuard.OpenDispatch();
        return runningPlugins
            .Where(e => Admitted(view, e.Key, e.Value.PluginTypeId))
            .Select(e => PluginCapabilities.Of<IDiscoveryProvider>(e.Value.Plugin))
            .OfType<IDiscoveryProvider>()
            .ToList();
    }

    public IReadOnlyCollection<IDeviceOnboardingProvider> GetOnboardingProviders()
    {
        using var view = generationGuard.OpenDispatch();
        return runningPlugins
            .Where(e => Admitted(view, e.Key, e.Value.PluginTypeId))
            .Select(e => PluginCapabilities.Of<IDeviceOnboardingProvider>(e.Value.Plugin))
            .OfType<IDeviceOnboardingProvider>()
            .ToList();
    }

    public PluginHealthReport GetHealth(Guid instanceId) => BoundedHealth.Read(instanceId);

    private PluginHealthReport ReadHealthUnbounded(Guid instanceId)
    {
        if (secretWaits.TryGet(instanceId, out var waiting))
            return new PluginHealthReport(PluginHealthStatus.Degraded, waiting.Reason, systemClock.UtcNow);
        if (!runningPlugins.ContainsKey(instanceId) && abandonedCalls.IsPending(instanceId))
            return new PluginHealthReport(PluginHealthStatus.Faulted, PreviousCopyStillRunning, systemClock.UtcNow);
        if (faultedPlugins.TryGetValue(instanceId, out var fault))
        {
            return new PluginHealthReport(PluginHealthStatus.Faulted, fault.ErrorMessage, DateTimeOffset.UtcNow);
        }

        if (!runningPlugins.TryGetValue(instanceId, out var entry))
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Instance is not running.", DateTimeOffset.UtcNow);
        }

        return entry.Plugin.GetHealth();
    }

    public string? GetPluginTypeId(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.PluginTypeId : null;

    public IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId) =>
        runningPlugins
            .Where(kvp => string.Equals(kvp.Value.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Key)
            .ToArray();

    void IRunningPluginGrants.ResetRecoveryBackoffs() => recoveryBackoff.ResetAll();

    IReadOnlyList<RunningPluginGrant> IRunningPluginGrants.RunningGrants() =>
        instanceGrantSnapshots.Select(entry => new RunningPluginGrant(entry.Key, entry.Value)).ToArray();

    bool IRunningPluginGrants.TryRequestReloadForGrant(
        Guid instanceId, PluginEffectiveGrant current, out Task<LaneAnswer> completion)
    {
        var (scheduled, requested) = RequestReloadForGrant(instanceId, current);
        completion = ObserveAnswerAsync(requested);
        return scheduled;
    }

    internal static bool GrantSnapshotMatches(PluginGrantSnapshot held, PluginEffectiveGrant current) =>
        !held.IsProvisional && held.Effective.Matches(current);

    long IRunningPluginInstances.NextReadSequence() => Interlocked.Increment(ref readSequences);

    IReadOnlyList<RunningInstanceRevision> IRunningPluginInstances.RunningRevisions() =>
        instanceRevisions.Values.ToArray();

    IReadOnlyList<FaultedPluginStatus> IPluginFaultSnapshot.Faulted()
    {
        Dictionary<Guid, (string PluginTypeId, string ErrorMessage)> standing;
        lock (standingFaultsGate)
        {
            standing = faultsStandingDuringAttempt.ToDictionary(entry => entry.Key, entry => entry.Value);
            foreach (var entry in faultedPlugins)
                standing[entry.Key] = entry.Value;
        }

        return standing.Where(entry => !secretWaits.TryGet(entry.Key, out _))
            .Select(entry => new FaultedPluginStatus(entry.Key, entry.Value.PluginTypeId, entry.Value.ErrorMessage))
            .OrderBy(fault => fault.InstanceId).ToArray();
    }

    IReadOnlyList<SecretWaitStatus> IPluginFaultSnapshot.WaitingForSecret() => secretWaits.Snapshot()
        .Select(entry => new SecretWaitStatus(entry.Key, entry.Value.Reason)).OrderBy(wait => wait.InstanceId).ToArray();

    Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthAsync(CancellationToken cancellationToken) =>
        BoundedHealth.ReadAsync(KnownInstanceIds().ToArray(), cancellationToken);

    Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthOfAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken) =>
        BoundedHealth.ReadAsync(KnownInstanceIds().Where(instanceIds.Contains).ToArray(), cancellationToken);

    private IEnumerable<Guid> KnownInstanceIds() =>
        runningPlugins.Keys.Concat(faultedPlugins.Keys).Concat(secretWaits.Snapshot().Select(entry => entry.Key)).Distinct();

    private BoundedHealthReads BoundedHealth =>
        LazyInitializer.EnsureInitialized(ref _boundedHealthReads, () => new BoundedHealthReads(ReadHealthUnbounded, RunningIncarnationOf, _timeProvider, logger));

    private long RunningIncarnationOf(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.Incarnation : 0;

    private BoundedHealthReads? _boundedHealthReads;

    IReadOnlyCollection<Guid> IRunningPluginInstances.FaultedNotRunning() =>
        faultedPlugins.Keys.Where(id => !runningPlugins.ContainsKey(id)).ToArray();

    IReadOnlyCollection<Guid> IRunningPluginInstances.PendingStarts()
    {
        var starting = new List<Guid>();
        foreach (var (id, lane) in lanes)
        {
            lock (lane.Gate)
            {
                if (lane.Pending.Any(op => !op.Superseded
                    && op.Kind is LaneRequestKind.Start or LaneRequestKind.Restart or LaneRequestKind.Reload or LaneRequestKind.ReloadForGrant))
                    starting.Add(id);
            }
        }

        return starting;
    }

    bool IRunningPluginInstances.TryRequestStopIfStale(
        Guid instanceId, long readSeq, out Task<LaneAnswer> completion)
    {
        var (scheduled, requested) = RequestStopIfStale(instanceId, readSeq);
        completion = scheduled
            ? ObserveAnswerAsync(requested)
            : Task.FromResult(LaneAnswers.Answer(
                DirectOutcome(LaneRequestKind.Stop, new CallResult.NotApplicable()), LaneRole.Observer));
        return scheduled;
    }

    bool IRunningPluginInstances.TryRequestRestartIfBehind(
        Guid instanceId, long storedRevision, long readSeq, out Task<LaneAnswer> completion)
    {
        recoveryBackoff.ResetIfBuiltBefore(instanceId, storedRevision);
        var (scheduled, requested) = RequestRestartIfBehind(instanceId, storedRevision, readSeq);
        completion = ObserveAnswerAsync(requested);
        return scheduled;
    }

    void IRunningPluginInstances.RequestForget(Guid instanceId) => _ = RequestForget(instanceId);

    public async Task<string?> GetPluginTypeIdAsync(Guid instanceId, CancellationToken ct = default)
    {
        var fromMemory = GetPluginTypeId(instanceId);
        if (fromMemory is not null)
            return fromMemory;

        using var scope = serviceScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstances
            .Where(p => p.Id == instanceId)
            .Select(p => p.PluginTypeId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public IReevePlugin? GetPlugin(Guid instanceId) =>
        TryGetAdmitted(instanceId, out var entry) ? entry.Plugin : null;

    public IReevePlugin? GetLoadedPlugin(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.Plugin : null;

    public PluginIncarnation? GetPluginIncarnation(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry)
            ? new PluginIncarnation(entry.Plugin, entry.Incarnation)
            : null;

    internal void RegisterTestPlugin(Guid instanceId, IReevePlugin plugin, string pluginTypeId, long configRevision = 0)
    {
        runningPlugins[instanceId] = (plugin, null!, pluginTypeId, null, string.Empty, null!, null!, Interlocked.Increment(ref _nextIncarnation));
        instanceRevisions[instanceId] = new RunningInstanceRevision(
            instanceId, Interlocked.Increment(ref readSequences), configRevision);
    }

    internal bool UnregisterTestPlugin(Guid instanceId)
    {
        instanceRevisions.TryRemove(instanceId, out _);
        return runningPlugins.TryRemove(instanceId, out _);
    }

    public Reeve.PluginAbstractions.Repairs.IRepairFlowFactory? GetRepairFlowFactory(Guid instanceId) =>
        TryGetAdmitted(instanceId, out var entry)
            ? PluginCapabilities.Of<Reeve.PluginAbstractions.Repairs.IRepairFlowFactory>(entry.Factory)
            : null;

    public IHttpEndpointPlugin? GetRunningEndpointPlugin(string pluginTypeId)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId))
        {
            return null;
        }

        using var view = generationGuard.OpenDispatch();
        foreach (var (instanceId, entry) in runningPlugins)
        {
            if (!string.Equals(entry.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            {
                continue;
            }

            if (PluginCapabilities.Of<IHttpEndpointPlugin>(entry.Plugin) is not { } endpoint)
            {
                continue;
            }

            if (instanceGrantedCodes.TryGetValue(instanceId, out var codes)
                && codes.Contains(PluginPermissions.HttpEndpoints)
                && Admitted(view, instanceId, entry.PluginTypeId))
            {
                return endpoint;
            }
        }

        return null;
    }

    public PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId)
    {
        var report = GetHealth(instanceId);
        var hasStart = lastStartedAtUtc.TryGetValue(instanceId, out var startedAt);
        var restartCount = restartCounts.TryGetValue(instanceId, out var count) ? count : 0;

        string? assemblyPath = null;
        string? pluginTypeId = null;
        if (runningPlugins.TryGetValue(instanceId, out var entry))
        {
            assemblyPath = string.IsNullOrEmpty(entry.AssemblyPath) ? null : entry.AssemblyPath;
            pluginTypeId = entry.PluginTypeId;
        }
        else if (faultedPlugins.TryGetValue(instanceId, out var fault))
        {
            pluginTypeId = string.IsNullOrEmpty(fault.PluginTypeId) ? null : fault.PluginTypeId;
        }

        var faultedReason = faultedPlugins.TryGetValue(instanceId, out var f) ? f.ErrorMessage : null;
        var waiting = secretWaits.TryGet(instanceId, out var secretWait) ? secretWait : null;

        return new PluginRuntimeHealthSnapshot(
            CurrentHealth: report.Status,
            HealthMessage: report.Message,
            LastStartedAtUtc: hasStart ? startedAt : null,
            RestartCount: restartCount,
            FaultedReason: faultedReason,
            AssemblyPath: assemblyPath,
            PluginTypeId: pluginTypeId,
            WaitingForSecret: waiting is not null,
            SecretWaitReason: waiting?.Reason);
    }

    public async Task ForgetInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _ = LaneAnswers.ForOwnCancel(LaneRequestKind.Forget, LaneRole.OwnerThrowing, IsStopping);
            return;
        }
        var outcome = await RequestForget(instanceId, cancellationToken).ConfigureAwait(false);
        _ = LaneAnswers.Answer(outcome, LaneRole.OwnerThrowing);
    }

    public async Task StopAllAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;
        var pendingIds = lanes.Where(pair =>
        {
            lock (pair.Value.Gate)
                return pair.Value.Pending.Count > 0;
        }).Select(pair => pair.Key);
        var ids = runningPlugins.Keys.Concat(pendingIds).Distinct().ToArray();
        var completions = ids.Select(id => (Id: id, Completion: RequestStop(id, cancellationToken))).ToArray();
        try
        {
            var exits = await Task.WhenAll(completions.Select(item => item.Completion)).WaitAsync(cancellationToken).ConfigureAwait(false);
            for (var index = 0; index < exits.Length; index++)
                if (LaneAnswers.Answer(exits[index], LaneRole.Observer).Result is CallResult.FailedToStop failed)
                    logger.LogWarning("Plugin instance {InstanceId} failed to stop: {Reason}", completions[index].Id, failed.Reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsStopping)
        {
            logger.LogWarning("Stopping plugin instances was cancelled; {Count} stop operations were requested.", completions.Length);
        }
    }

    public string? GetLoadedAssemblySha(string assemblyPath)
        => loadedAssemblyShas.TryGetValue(assemblyPath, out var sha) ? sha : null;

    public IEnumerable<string> GetLoadedAssemblyPaths()
        => runningPlugins.Values
            .Select(e => e.AssemblyPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase);


    public void MarkRequiresRestart(Guid instanceId, string? reason)
        => remedies[instanceId] = (ActivationRemedy.Restart, reason);

    public string? GetRequiresRestart(Guid instanceId) => ReasonOf(instanceId, ActivationRemedy.Restart);

    public void MarkHostUpgradeRequired(Guid instanceId, string? reason)
        => remedies[instanceId] = (ActivationRemedy.UpgradeHost, reason);

    public string? GetHostUpgradeRequired(Guid instanceId) => ReasonOf(instanceId, ActivationRemedy.UpgradeHost);

    public void MarkArtifactRejected(Guid instanceId, string? reason)
        => remedies[instanceId] = (ActivationRemedy.ReplaceArtifact, reason);

    public string? GetArtifactRejected(Guid instanceId) => ReasonOf(instanceId, ActivationRemedy.ReplaceArtifact);

    public void ClearRemedy(Guid instanceId) => remedies.TryRemove(instanceId, out _);

    private string? ReasonOf(Guid instanceId, ActivationRemedy remedy) =>
        remedies.TryGetValue(instanceId, out var slot) && slot.Remedy == remedy ? slot.Reason : null;

}

public sealed class PluginInstanceRecoveryHostedService(
    PluginInstanceManager pluginInstanceManager,
    Reeve.Application.Bootstrap.ISafeModeState safeModeState,
    IOptions<PluginsOptions> options,
    TimeProvider time,
    ILogger<PluginInstanceRecoveryHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    private long passes;

    internal long Passes => Interlocked.Read(ref passes);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeModeState.IsActive)
        {
            return;
        }

        var interval = options.Value.InstanceSweepInterval;

        try
        {
            await Task.Delay(interval < InitialDelay ? interval : InitialDelay, time, stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(interval, time);
            do
            {
                if (safeModeState.IsActive)
                {
                    continue;
                }

                try
                {
                    var recovered = await pluginInstanceManager.RecoverEnabledInstancesAsync(stoppingToken).ConfigureAwait(false);
                    if (recovered > 0)
                    {
                        logger.LogInformation("Recovery sweep requested {Count} previously-stranded plugin start(s).", recovered);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Plugin-instance recovery sweep failed; will retry on the next interval.");
                }

                Interlocked.Increment(ref passes);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }
}

internal sealed record SecretWaitState(string Reference, string Reason, int Attempt, DateTimeOffset RetryAtUtc);

internal sealed class SecretReferenceWaitTracker
{
    private readonly ConcurrentDictionary<Guid, SecretWaitState> waits = new();

    public (SecretWaitState State, bool ReasonChanged) RecordFailure(
        Guid instanceId, string reference, SecretProviderFailureKind failureKind, DateTimeOffset now)
    {
        var reason = $"Waiting for secret reference '{reference}': {failureKind}.";
        waits.TryGetValue(instanceId, out var current);
        var attempt = current is null ? 1 : current.Attempt + 1;
        var state = new SecretWaitState(reference, reason, attempt,
            now + SecretReferenceRetryPolicy.DelayForAttempt(attempt));
        waits[instanceId] = state;
        return (state, current is null || !string.Equals(current.Reason, reason, StringComparison.Ordinal));
    }

    public bool IsRetryDue(Guid instanceId, DateTimeOffset now) =>
        !waits.TryGetValue(instanceId, out var wait) || wait.RetryAtUtc <= now;

    public bool TryGet(Guid instanceId, out SecretWaitState state) => waits.TryGetValue(instanceId, out state!);

    public bool Clear(Guid instanceId) => waits.TryRemove(instanceId, out _);

    public IReadOnlyList<KeyValuePair<Guid, SecretWaitState>> Snapshot() => waits.ToArray();
}

internal static class SecretReferenceRetryPolicy
{
    public static TimeSpan DelayForAttempt(int attempt)
    {
        if (attempt < 1) throw new ArgumentOutOfRangeException(nameof(attempt));
        return TimeSpan.FromSeconds(attempt >= 9 ? 300 : Math.Pow(2, attempt));
    }
}
