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
using Reeve.PluginPackaging;
using StackExchange.Redis;
using Reeve.Application.Secrets;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins;

using RunningEntry = (Reeve.PluginAbstractions.IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, string AssemblyPath, Reeve.PluginAbstractions.IPluginFactory Factory, Reeve.PluginAbstractions.IPluginHostServices HostServices, long Incarnation);

public abstract record PluginInstalledAssemblyResolution
{
    private PluginInstalledAssemblyResolution() { }
    public sealed record Found(string Path) : PluginInstalledAssemblyResolution
    {
        public UnmetSdkFloor? UnmetFloor { get; init; }
    }
    public sealed record Refused(Reeve.Application.Versioning.PluginEntry.Refused Reason) : PluginInstalledAssemblyResolution;
    public sealed record Missing : PluginInstalledAssemblyResolution;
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
    IPluginInstanceRowStore instanceRows,
    TimeProvider timeProvider,
    Reeve.Infrastructure.Cluster.ReplicaEligibility eligibility,
    Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard generationGuard,
    PluginRuntimeRecords runtimeRecords,
    IPluginAssemblyPaths assemblyPaths,
    Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes pooledTypes,
    Reeve.Infrastructure.Plugins.Pools.Pooled.IPluginAssemblyHashes assemblyHashes,
    Reeve.Infrastructure.Plugins.Pools.IPooledCopyRule poolHostRule,
    Func<Reeve.Infrastructure.Plugins.Pools.Supervision.IRemotePlugins> remotePlugins,
    ISystemAlertBus? systemAlertBus = null,
    IPluginReloadGuard? reloadGuard = null,
    IHostApplicationLifetime? lifetime = null,
    Reeve.Infrastructure.Plugins.Pools.Supervision.IPooledInstances? pooledInstances = null) : IPluginInstanceManager, IOutputPluginsByType, IRunningPluginGrants, IRunningPluginPools, IRunningPluginInstances, IPluginFaultSnapshot, Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter
{
    internal const string PluginInstanceEntityType = "PluginInstance";
    internal const string DrainFailedAction = "plugin.drain.failed";

    internal static readonly TimeSpan DrainCaptureBudget = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LifecycleCallBudget = PluginLifecycleCall.Budget;
    internal const string PreviousCopyStillRunning =
        "The previous copy of this instance has not finished stopping or starting; the instance cannot start again until that call returns or the backend restarts.";

    private CancellationToken StoppingToken => lifetime?.ApplicationStopping ?? CancellationToken.None;
    private readonly TimeProvider _timeProvider = timeProvider;

    private long _nextIncarnation;

    private readonly ConcurrentDictionary<Guid, (IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, string AssemblyPath, IPluginFactory Factory, IPluginHostServices HostServices, long Incarnation)> runningPlugins = new();

    private readonly ConcurrentDictionary<string, string> installedVersionByPath = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<Guid, StandingFault> faultedPlugins = new();
    private readonly PluginAbandonedCalls abandonedCalls = new();
    private readonly SecretReferenceWaitTracker secretWaits = new();
    private readonly PluginRecoveryBackoff recoveryBackoff = new();

    private readonly ConcurrentDictionary<Guid, StandingFault> faultsStandingDuringAttempt = new();
    private readonly Lock standingFaultsGate = new();

    private readonly ConcurrentDictionary<Guid, IReadOnlyCollection<string>> instanceGrantedCodes = new();

    private readonly ConcurrentDictionary<Guid, PluginGrantSnapshot> instanceGrantSnapshots = new();

    private readonly ConcurrentDictionary<Guid, RunningInstanceRevision> instanceRevisions = new();

    private long readSequences;

    private readonly ConcurrentDictionary<string, string> loadedAssemblyShas = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<Guid, (ActivationRemedy Remedy, string? Reason)> remedies = new();

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> lastStartedAtUtc = new();
    private readonly ConcurrentDictionary<Guid, int> restartCounts = new();
    private readonly ConcurrentDictionary<Guid, Reeve.Infrastructure.Plugins.Pools.Supervision.SupervisorState> supervisorStates = new();

    internal ILogger Logger => logger;
    internal PluginRuntimeRecords RuntimeRecords => runtimeRecords;
    internal PluginRegistry Registry => pluginRegistry;
    internal IServiceScopeFactory ScopeFactory => serviceScopeFactory;
    internal ISystemClock Clock => systemClock;
    internal ILoggerFactory LoggerFactory => loggerFactory;
    internal IPluginInstanceRowStore InstanceRows => instanceRows;
    internal Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard GenerationGuard => generationGuard;
    internal IPluginHostServicesFactory HostServicesFactory => hostServicesFactory;
    internal IPluginSystemUserResolver SystemUserResolver => systemUserResolver;
    internal DomainMetrics Metrics => domainMetrics;
    internal IPluginReloadGuard ReloadGuard => reloadGuard ?? IPluginReloadGuard.None;
    internal ConcurrentDictionary<Guid, RunningEntry> RunningPlugins => runningPlugins;
    internal ConcurrentDictionary<Guid, StandingFault> FaultedPlugins => faultedPlugins;
    internal ConcurrentDictionary<Guid, Reeve.Infrastructure.Plugins.Pools.Supervision.SupervisorState> SupervisorStates => supervisorStates;
    internal PluginAbandonedCalls AbandonedCalls => abandonedCalls;
    internal SecretReferenceWaitTracker SecretWaits => secretWaits;
    internal PluginRecoveryBackoff RecoveryBackoff => recoveryBackoff;
    internal ConcurrentDictionary<string, string> LoadedAssemblyShas => loadedAssemblyShas;
    internal PluginInstanceLifecycleCalls LifecycleCalls => new(abandonedCalls, _timeProvider, logger);
    internal PluginWorkloadIngestionHooks WorkloadIngestion => new(serviceScopeFactory, logger);

    internal ValueTask<string> HashAssemblyAsync(string assemblyPath) => assemblyHashes.OfAsync(assemblyPath, StoppingToken);

    internal long NextReadSequence() => Interlocked.Increment(ref readSequences);

    internal long NextIncarnation() => Interlocked.Increment(ref _nextIncarnation);

    internal void NoteStarted(Guid instanceId)
    {
        lastStartedAtUtc[instanceId] = systemClock.UtcNow;
        remedies.TryRemove(instanceId, out _);
        restartCounts.AddOrUpdate(instanceId, 0, (_, current) => current + 1);
    }

    internal InfrastructureDeviceEventSink CreateEventSink(Guid instanceId, string pluginTypeId, DeviceIngestViewCache ingestViewCache) =>
        new(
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

    internal PluginIssueRegistry CreateIssueRegistry(Guid instanceId, string pluginTypeId) =>
        new(
            instanceId,
            serviceScopeFactory,
            systemClock,
            loggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{instanceId:N}.IssueRegistry"),
            systemAlertBus);

    public async Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var answer = await AwaitStartAsync(instanceId, LaneRole.OwnerThrowing, cancellationToken).ConfigureAwait(false);
        Deliver(answer, cancellationToken);
    }

    public async Task<CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
        (await AwaitStartAsync(instanceId, LaneRole.OwnerResult, cancellationToken).ConfigureAwait(false)).Result;

    private async Task<LaneAnswer> AwaitStartAsync(Guid id, LaneRole ownerRole, CancellationToken ct)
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

    public Task<int> RecoverEnabledInstancesAsync(CancellationToken cancellationToken) =>
        new PluginInstanceRecovery(this).RecoverEnabledInstancesAsync(cancellationToken);

    internal static bool RunsInPool(PluginAssemblyPathSelection resolved, RegisteredFactory? registered) =>
        resolved is not PluginAssemblyPathSelection.Missing
        || registered?.Factory is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactory;

    IReadOnlyList<Guid> Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter.SelectInstancesNeedingRecovery(
        IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances) => SelectInstancesNeedingRecovery(enabledInstances);

    bool Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter.TryRequestStart(Guid instanceId, out Task<LaneAnswer> completion) =>
        TryRequestStart(instanceId, out completion);

    internal bool TryRequestStart(Guid instanceId, out Task<LaneAnswer> completion)
    {
        var (how, requested) = RequestStart(instanceId, CancellationToken.None);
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
            .Where(instance => !OwnedBySupervisor(instance.Id))
            .Select(instance => instance.Id)
            .Distinct()
            .ToList();

    internal static readonly TimeSpan StartedWait = TimeSpan.FromSeconds(20);

    public async Task WhenStartedAsync(Guid instanceId, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (pooledInstances is { } pooled && pooled.ServesLiveType(pluginTypeId))
        {
            await pooled.WhenStartedAsync(instanceId, StartedWait, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static readonly TimeSpan SupervisedRunWait =
        Reeve.Infrastructure.Plugins.Pools.Supervision.PoolInstanceReconciler.EnsureDeadline + (2 * Reeve.PluginHost.Grains.Supervision.SupervisorTimings.StepBudget);

    public async Task<CallResult> WhenSupervisedRunsAsync(Guid instanceId, string version, CancellationToken cancellationToken)
    {
        if (runtimeRecords.Get(instanceId) is not { Status: InstanceStatus.Running or InstanceStatus.Starting })
        {
            return new CallResult.NotApplicable();
        }

        if (RunsAt(instanceId, version))
        {
            return new CallResult.Ok(version);
        }

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(string _)
        {
            if (RunsAt(instanceId, version))
            {
                reached.TrySetResult();
            }
        }

        using var deadline = new CancellationTokenSource(SupervisedRunWait, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        runtimeRecords.Changed += OnChanged;
        try
        {
            EnsurePooledInstances();
            OnChanged(string.Empty);
            try
            {
                await reached.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                return new CallResult.Ok(version);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CallResult.Cancelled();
            }
            catch (OperationCanceledException)
            {
                return new CallResult.Failed(SupervisedRunTimeoutReason(instanceId, version), null)
                {
                    UnsettledPoolId = pooledInstances?.PoolOf(instanceId),
                };
            }
        }
        finally
        {
            runtimeRecords.Changed -= OnChanged;
        }
    }

    private string SupervisedRunTimeoutReason(Guid instanceId, string version)
    {
        var observed = runtimeRecords.Get(instanceId) is { Status: InstanceStatus.Running, Version: { Length: > 0 } running } ? running : null;
        var runs = observed is null
            ? $"does not run {version} in its pool,"
            : $"runs {observed} in its pool, not {version},";
        var reason = $"Plugin instance {instanceId} {runs} {SupervisedRunWait.TotalSeconds:0} seconds after the pool was asked for it; its pool supervisor carries on.";
        return FaultedPlugins.TryGetValue(instanceId, out var fault) ? $"{reason} The pool reports: {fault.ErrorMessage}" : reason;
    }

    private bool RunsAt(Guid instanceId, string version) =>
        runtimeRecords.Get(instanceId) is { Status: InstanceStatus.Running } record
        && string.Equals(record.Version, version, StringComparison.Ordinal);

    internal bool SupervisorHolds => pooledInstances is not null;

    public bool IsSupervised(Guid instanceId) => OwnedBySupervisor(instanceId);

    internal bool OwnedBySupervisor(Guid instanceId) => pooledInstances?.Owns(instanceId) ?? false;

    internal void EnsurePooledInstances() => pooledInstances?.Ensure();

    internal async Task<CallExit> StartInstanceInternalAsync(Guid instanceId, InstanceLane lane, LaneOperation op)
    {
        op.StartHalfBegan = true;
        var carriedFault = CarryStandingFault(instanceId);
        try
        {
            var exit = await new PluginInstanceStartAttempt(this, instanceId, lane, op).RunAsync().ConfigureAwait(false);
            if (exit.Result is CallResult.Ok)
                recoveryBackoff.Reset(instanceId);
            else if (exit.Result is CallResult.Failed
                && (exit.Failure?.SourceException is not { } failure || !Pools.Pooled.PooledCallFailures.WaitsForPool(failure)))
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

    internal static string WarnedStartFailure(string failure, string? compatibilityWarning) =>
        compatibilityWarning is null
            ? failure
            : $"{SdkCompatibility.TooOldCode}: {compatibilityWarning} It was loaded only because compatibility is set to warn, "
              + $"and its start failed: {failure} Upgrade Reeve, or install a release this host supports.";

    internal readonly record struct StartRefusal(string Failure, string? Occurrence, bool HostUpgradeCures);

    internal static StartRefusal StartRefusalOf(Exception ex, string? compatibilityWarning)
    {
        var verification = ex as Pools.Pooled.PooledPluginCallException;
        return new StartRefusal(
            WarnedStartFailure(verification?.VerificationProblem ?? ex.Message, compatibilityWarning),
            verification?.VerificationProblem is null ? null : verification.Message,
            compatibilityWarning is not null);
    }

    internal static string? UnmetFloorWarning(PluginAssemblyPathSelection.Resolved? selected) =>
        selected?.UnmetFloor?.Message;

    internal Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection SelectNativeType(
        Guid instanceId, string pluginTypeId, string assemblyPath)
    {
        var selection = pooledTypes.FactoryAt(pluginTypeId, assemblyPath);
        if (selection is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused typeRefusal)
        {
            var refusalLevel = recoveryBackoff.IsNewRefusal(instanceId, typeRefusal.Occurrence) ? LogLevel.Error : LogLevel.Debug;
            if (logger.IsEnabled(refusalLevel))
            {
                logger.Log(
                    refusalLevel,
                    "Plugin instance {InstanceId} ({PluginTypeId}) NOT started ({Code}): {Problem}",
                    instanceId, pluginTypeId, typeRefusal.Code, typeRefusal.Problem);
            }
        }

        return selection;
    }

    internal CallExit Faulted(Guid instanceId, string pluginTypeId, string? recordVersion, string? occurrenceVersion,
        string reason, string? occurrenceReason = null, bool repeatsOnBoot = false, bool upgradeHostCures = false,
        string? awayPoolId = null, string? unsettledPoolId = null, bool occurrenceAlreadyRecorded = false)
    {
        RecordFault(
            instanceId, pluginTypeId, recordVersion, occurrenceVersion, occurrenceReason ?? reason,
            occurrenceAlreadyRecorded);
        return new CallExit(
            new CallResult.Failed(reason, occurrenceVersion)
            {
                RepeatsOnBoot = repeatsOnBoot, UpgradeHostCures = upgradeHostCures, AwayPoolId = awayPoolId,
                UnsettledPoolId = unsettledPoolId,
            }, null);
    }

    private void RecordFault(
        Guid instanceId, string pluginTypeId, string? recordVersion, string? occurrenceVersion,
        string occurrenceReason, bool occurrenceAlreadyRecorded = false)
    {
        runtimeRecords.SetFinal(instanceId, pluginTypeId, recordVersion, InstanceStatus.Faulted);
        if (!occurrenceAlreadyRecorded)
            runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Instance(instanceId), occurrenceVersion, occurrenceReason);
    }

    internal CallExit FaultedByRefusal(
        Guid instanceId, string pluginTypeId, string? pin, Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused refusal)
    {
        RecordFault(instanceId, pluginTypeId, pin, pin, refusal.Occurrence);
        return new CallExit(CallResult.Failed.Refusal(refusal.Problem, pin, refusal.RepeatsOnBoot, refusal.UpgradeHostCures), null);
    }

    internal bool IsStopping => runtimeRecords.IsStopping || StoppingToken.IsCancellationRequested;

    internal bool IsCallerCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && (cancellationToken.IsCancellationRequested || IsStopping);

    internal CallResult CancellationResult() =>
        IsStopping ? new CallResult.Refused(RefusalKind.Stopping) : new CallResult.Cancelled();

    private static CallResult Finish(CallResult result, bool stopping) =>
        stopping && result is not (CallResult.Ok or CallResult.Stopped) ? new CallResult.Refused(RefusalKind.Stopping) : result;

    internal string? RunningVersionOf(Guid instanceId) => runtimeRecords.Get(instanceId)?.Version;

    internal Task StopAndDisposeUnpublishedPluginAsync(
        Guid instanceId, IReevePlugin plugin, CancellationToken cancellationToken) =>
        LifecycleCalls.StopAndDisposeUnpublishedAsync(instanceId, plugin, cancellationToken);

    internal async Task<(Guid RepositoryId, PluginManifestPermissions Requested, bool Provisional)> ResolveRequestedAsync(
        PluginManifestPermissions builtInRequested, string pluginTypeId, bool logFailure, CancellationToken cancellationToken)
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

    internal PluginAssemblyPathSelection ResolveAssemblyPathAndPin(string pluginTypeId)
    {
        var selection = assemblyPaths.Resolve(pluginTypeId);
        if (selection is PluginAssemblyPathSelection.Resolved resolved)
        {
            if (resolved.Pin is not null)
                installedVersionByPath[resolved.Path] = resolved.Pin;
            else
                installedVersionByPath.TryRemove(resolved.Path, out _);
        }
        return selection;
    }

    internal async Task AuditEntryRefusalAsync(
        Guid instanceId, string pluginTypeId, string code, int? requiredRuntimeMajor, CancellationToken cancellationToken)
    {
        if (!recoveryBackoff.IsNewRefusal(instanceId, $"load.rejected: {code} {requiredRuntimeMajor}"))
            return;
        using var scope = serviceScopeFactory.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await writer.WriteAsync(new AuditEntry(null, "plugin.load.rejected", PluginInstanceEntityType, instanceId,
            new { instanceId, pluginTypeId, reason = code, requiredRuntimeMajor }), cancellationToken);
    }

    internal static (string Code, string Reason) DescribeEntryRefusal(Reeve.Application.Versioning.PluginEntry.Refused refusal) =>
        (refusal.Reason, refusal.Describe());

    internal string? ResolvePinnedInstalledVersion(string pluginTypeId) =>
        assemblyPaths.ReadPinnedInstalledVersion(pluginTypeId).Pin;

    internal static PluginInstalledAssemblyResolution ResolveInstalledAssemblyPath(
        IReadOnlyList<string> pluginRoots, string pluginTypeId, string? targetVersion, ILogger logger,
        Reeve.Application.Versioning.IHostRuntimeVersion host, Guid? installationId = null, string? refusalRoot = null)
    {
        var candidates = new List<InstalledPluginManifest>();
        foreach (var pluginsPath in InstalledPluginFiles.ExistingRoots(pluginRoots))
        {
            foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(pluginsPath, invalidManifestPath => logger.LogWarning(
                "Ignoring malformed plugin manifest at '{Path}' while resolving '{PluginTypeId}'.",
                invalidManifestPath, pluginTypeId)))
            {
                if (manifest.PluginTypeId.Equals(pluginTypeId, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(manifest);
            }
        }

        var choice = InstalledManifestSelection.Choose(candidates, targetVersion, installationId, refusalRoot, m => m.ResolveEntry(host));
        switch (choice.Outcome)
        {
            case InstalledManifestOutcome.Chosen:
            {
                var chosen = (Reeve.Application.Versioning.PluginEntry.Resolved)choice.Entry!;
                return new PluginInstalledAssemblyResolution.Found(chosen.EntryPath) { UnmetFloor = chosen.UnmetFloor is { } unmet ? new UnmetSdkFloor(unmet, host.SdkVersion) : null };
            }
            case InstalledManifestOutcome.EntryRefused:
                return new PluginInstalledAssemblyResolution.Refused((Reeve.Application.Versioning.PluginEntry.Refused)choice.Entry!);
            case InstalledManifestOutcome.EntryDllMissing:
            case InstalledManifestOutcome.NotManagedAssembly:
                logger.LogWarning(
                    "The installed assembly of plugin '{PluginTypeId}' in '{Directory}' is refused ({Code}); no other directory is used in its place.",
                    pluginTypeId, choice.Winner!.DirectoryPath, choice.Code);
                break;
            case InstalledManifestOutcome.PinnedVersionMissing:
                logger.LogWarning(
                    "Part 1: pinned installed version '{TargetVersion}' for plugin '{PluginTypeId}' matched no on-disk install directory in any plugin root; the current assembly remains selected.",
                    targetVersion, pluginTypeId);
                break;
        }

        return new PluginInstalledAssemblyResolution.Missing();
    }

    internal string NotLoadedText(string pluginTypeId)
    {
        var latest = runtimeRecords.Read(pluginTypeId).Occurrences
            .Where(occurrence => occurrence.Key.Subject is FaultSubject.Registration)
            .MaxBy(occurrence => occurrence.LatestSequence);
        return latest is null ? $"Plugin type '{pluginTypeId}' is not loaded." : Catalogue.NativePluginRefusals.ProblemOf(latest.LatestReason);
    }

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
        return await StartInstanceInternalAsync(instanceId, lane, op).ConfigureAwait(false);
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

    internal Task<CallExit> StopCoreAsync(Guid instanceId, RunningEntry? detached, CancellationToken cancellationToken, bool preserveStandingFault = false) =>
        new PluginInstanceTeardown(this, instanceId).StopAsync(detached, preserveStandingFault, cancellationToken);

    internal async Task ResumeWorkloadIngestionAsync(Guid instanceId, bool resync)
    {
        await WorkloadIngestion.TryActivateAsync(instanceId).ConfigureAwait(false);
        if (resync)
        {
            await RequestSessionResyncAsync(instanceId).ConfigureAwait(false);
        }
    }

    internal async Task RequestSessionResyncAsync(Guid instanceId)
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
            LogSessionResyncFailed(logger, ex, instanceId);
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
        if (!op.MayStart)
            return CallExit.Abandon();
        if (PeekRunningType(instanceId) is not { } runningTypeId)
        {
            return new CallExit(
                new CallResult.Gone(), ExceptionDispatchInfo.Capture(new PluginInstanceNotRunningException(instanceId)));
        }

        try
        {
            return await new PluginInstanceReload(this, instanceId, runningTypeId, lane, op).RunAsync().ConfigureAwait(false);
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
                LogReloadPluginInstanceCancelled(logger, instanceId);
                return CallExit.Abandon();
            }

            logger.LogError(ex, "Failed to reload plugin instance {InstanceId}.", instanceId);
            return new CallExit(new CallResult.Failed(ex.Message, null), ExceptionDispatchInfo.Capture(ex));
        }
    }

    private string? PeekRunningType(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.PluginTypeId : null;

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
        return RemoteCapability<IInputPlugin>(instanceId);
    }

    public IDeviceEventSink? GetDeviceEventSink(Guid instanceId)
        => TryGetAdmitted(instanceId, out var entry) ? entry.EventSink : null;

    public bool IsInstanceRunning(Guid instanceId) =>
        runningPlugins.ContainsKey(instanceId) || (pooledInstances?.IsRunning(instanceId) ?? false);

    public IOutputPlugin? GetOutputPlugin(Guid instanceId) =>
        TryGetDispatchable(instanceId, out var plugin, out _) ? PluginCapabilities.Of<IOutputPlugin>(plugin) : RemoteCapability<IOutputPlugin>(instanceId);

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        WithRemote(OutputPluginsOfType(null), RemoteCapabilities<IOutputPlugin>());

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
        var local = LocalPeerCallableInstances().Select(item => (item.InstanceId, Plugin: (item.PluginTypeId, item.Handler))).ToList();
        var remote = RemoteInstances()
            .Select(instance => (instance.InstanceId, Plugin: (instance.PluginTypeId, Handler: PluginCapabilities.Of<IPeerCallHandler>(instance.Plugin))))
            .Where(item => item.Plugin.Handler is { ExposesPeerCalls: true })
            .Select(item => (item.InstanceId, Plugin: (item.Plugin.PluginTypeId, Handler: item.Plugin.Handler!)));
        return [.. WithRemote(local, remote).Select(item => (item.InstanceId, item.Plugin.PluginTypeId, item.Plugin.Handler))];
    }

    private List<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> LocalPeerCallableInstances()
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
        var local = runningPlugins
            .Where(e => Admitted(view, e.Key, e.Value.PluginTypeId))
            .Select(e => (InstanceId: e.Key, Plugin: PluginCapabilities.Of<IDeviceOnboardingProvider>(e.Value.Plugin)))
            .Where(e => e.Plugin is not null)
            .Select(e => (e.InstanceId, Plugin: e.Plugin!));
        return [.. WithRemote(local.ToList(), RemoteCapabilities<IDeviceOnboardingProvider>()).Select(item => item.Plugin)];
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
            return pooledInstances?.HealthOf(instanceId)
                ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Instance is not running.", DateTimeOffset.UtcNow);
        }

        return entry.Plugin.GetHealth();
    }

    public string? GetPluginTypeId(Guid instanceId) =>
        LocalPluginTypeId(instanceId) ?? RemoteOf(instanceId)?.PluginTypeId;

    private string? LocalPluginTypeId(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.PluginTypeId : null;

    public IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId) =>
        runningPlugins
            .Where(kvp => string.Equals(kvp.Value.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Key)
            .ToArray();

    void IRunningPluginGrants.ResetRecoveryBackoffs()
    {
        recoveryBackoff.ResetAll();
        pooledInstances?.ResetBackoffs();
    }

    IReadOnlyList<RunningPluginGrant> IRunningPluginGrants.RunningGrants() =>
        instanceGrantSnapshots.Select(entry => new RunningPluginGrant(entry.Key, entry.Value)).ToArray();

    bool IRunningPluginGrants.TryRequestReloadForGrant(
        Guid instanceId, PluginEffectiveGrant current, out Task<LaneAnswer> completion)
    {
        var (scheduled, requested) = RequestReloadForGrant(instanceId, current);
        completion = ObserveAnswerAsync(requested);
        return scheduled;
    }

    IReadOnlyDictionary<Guid, string> IRunningPluginPools.RunningPools()
    {
        Dictionary<Guid, string> running = [];
        foreach (var (instanceId, _, poolId) in pooledInstances?.Running() ?? [])
        {
            running[instanceId] = poolId;
        }

        return running;
    }

    internal static bool GrantSnapshotMatches(PluginGrantSnapshot held, PluginEffectiveGrant current) =>
        !held.IsProvisional && held.Effective.Matches(current);

    long IRunningPluginInstances.NextReadSequence() => Interlocked.Increment(ref readSequences);

    IReadOnlyList<RunningInstanceRevision> IRunningPluginInstances.RunningRevisions() =>
        instanceRevisions.Values.ToArray();

    IReadOnlyList<FaultedPluginStatus> IPluginFaultSnapshot.Faulted() =>
        CopyStandingFaults().Select(fault => new FaultedPluginStatus(fault.InstanceId, fault.PluginTypeId, fault.Message)).ToArray();

    IReadOnlyList<StandingPluginFault> IPluginFaultSnapshot.StandingFaults() => CopyStandingFaults();

    private StandingPluginFault[] CopyStandingFaults()
    {
        Dictionary<Guid, StandingFault> standing;
        lock (standingFaultsGate)
        {
            standing = faultsStandingDuringAttempt.ToDictionary(entry => entry.Key, entry => entry.Value);
            foreach (var entry in faultedPlugins)
                standing[entry.Key] = entry.Value;
        }

        return standing.Where(entry => !secretWaits.TryGet(entry.Key, out _))
            .Select(entry => new StandingPluginFault(entry.Key, entry.Value.PluginTypeId, entry.Value.ErrorMessage, entry.Value.AwayPoolId))
            .OrderBy(fault => fault.InstanceId).ToArray();
    }

    IReadOnlyList<SecretWaitStatus> IPluginFaultSnapshot.WaitingForSecret() => secretWaits.Snapshot()
        .Select(entry => new SecretWaitStatus(entry.Key, entry.Value.Reason)).OrderBy(wait => wait.InstanceId).ToArray();

    async Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthAsync(CancellationToken cancellationToken) =>
        WithSupervisorStates(await BoundedHealth.ReadAsync(KnownInstanceIds().ToArray(), cancellationToken).ConfigureAwait(false));

    async Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthOfAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken) =>
        WithSupervisorStates(await BoundedHealth.ReadAsync(KnownInstanceIds().Where(instanceIds.Contains).ToArray(), cancellationToken).ConfigureAwait(false));

    private PluginInstanceHealthStatus[] WithSupervisorStates(IReadOnlyList<PluginInstanceHealthStatus> health) =>
        [.. health.Select(status => SupervisorStates.TryGetValue(status.InstanceId, out var state) ? status with { SupervisorState = state.ToString() } : status)];

    private IEnumerable<Guid> KnownInstanceIds() =>
        runningPlugins.Keys
            .Concat(faultedPlugins.Keys)
            .Concat(secretWaits.Snapshot().Select(entry => entry.Key))
            .Concat(SupervisorStates.Keys)
            .Concat(pooledInstances?.Running().Select(running => running.InstanceId) ?? [])
            .Distinct();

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

    void IRunningPluginInstances.RequestForget(Guid instanceId) => _ = RequestForget(instanceId, CancellationToken.None);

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
        TryGetAdmitted(instanceId, out var entry) ? entry.Plugin : RemoteOf(instanceId)?.Plugin;

    public bool IsPermissionGranted(Guid instanceId, string permission) =>
        instanceGrantedCodes.TryGetValue(instanceId, out var codes) && codes.Contains(permission);

    public IReevePlugin? GetLoadedPlugin(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) ? entry.Plugin : SupervisedOf(instanceId);

    private Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance? SupervisedOf(Guid instanceId) =>
        RemoteOf(instanceId)?.Plugin as Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance;

    public IReevePlugin? GetLoadedOrRemotePlugin(Guid instanceId) =>
        GetLoadedPlugin(instanceId) ?? RemoteOf(instanceId)?.Plugin;

    public PluginIncarnation? GetPluginIncarnation(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry)
            ? new PluginIncarnation(entry.Plugin, entry.Incarnation)
            : SupervisedOf(instanceId) is { } proxy ? new PluginIncarnation(proxy, proxy.Incarnation) : null;

    internal void RegisterTestPlugin(Guid instanceId, IReevePlugin plugin, string pluginTypeId, long configRevision = 0)
    {
        runningPlugins[instanceId] = (plugin, null!, pluginTypeId, string.Empty, null!, null!, Interlocked.Increment(ref _nextIncarnation));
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

        return LocalEndpointPlugin(pluginTypeId) ?? RemoteEndpointPlugin(pluginTypeId);
    }

    private IHttpEndpointPlugin? LocalEndpointPlugin(string pluginTypeId)
    {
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

            if (IsPermissionGranted(instanceId, PluginPermissions.HttpEndpoints)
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

    public string? GetLoadedAssemblyPath(Guid instanceId) =>
        runningPlugins.TryGetValue(instanceId, out var entry) && !string.IsNullOrEmpty(entry.AssemblyPath) ? entry.AssemblyPath : null;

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


    [LoggerMessage(Level = LogLevel.Information, Message = "Recovered previously-stranded plugin instance {InstanceId}.")]
    internal static partial void LogRecoveredPreviouslyStrandedPluginInstance(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Recovery start for plugin instance {InstanceId} ended without starting.")]
    internal static partial void LogRecoveryStartEndedWithoutStart(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) waits for the pool {PoolId}, which is {Absence}.")]
    internal static partial void LogStartWaitsForPool(ILogger logger, Guid instanceId, string pluginTypeId, string poolId, string absence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) waits for its plugin type to be assigned to a pool.")]
    internal static partial void LogStartWaitsForPlacement(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Recovery start for plugin instance {InstanceId} met no pool; the next sweep retries it.")]
    internal static partial void LogRecoveryStartMetNoPool(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) started in place.")]
    internal static partial void LogPluginInstanceStartedInPlace(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Hashed {AssemblyPath}: {Sha}")]
    internal static partial void LogAssemblyHashed(ILogger logger, string assemblyPath, string sha);

    [LoggerMessage(Level = LogLevel.Information, Message = "Start of plugin instance {InstanceId} ({PluginTypeId}) was cancelled.")]
    internal static partial void LogStartPluginInstanceCancelled(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: type '{PluginTypeId}' is registration-only (e.g. a workflow-block or trigger provider) and has no runnable instance; skipping start.")]
    internal static partial void LogSkippedRegistrationOnlyType(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) was not started: its row is {Row}.")]
    internal static partial void LogPluginInstanceNotStartedRow(ILogger logger, Guid instanceId, string pluginTypeId, string row);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} stopped.")]
    internal static partial void LogPluginInstanceStopped(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Asking the sessions of plugin instance {InstanceId} to resend their state failed.")]
    private static partial void LogSessionResyncFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reload of plugin instance {InstanceId} was cancelled.")]
    private static partial void LogReloadPluginInstanceCancelled(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Starting reload of plugin instance {InstanceId}.")]
    internal static partial void LogStartingReloadPluginInstance(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} reloaded successfully.")]
    internal static partial void LogPluginInstanceReloadedSuccessfully(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reload of plugin instance {InstanceId} ({PluginTypeId}) could not check the egress proxy address of its target before the stop; the start checks it again.")]
    internal static partial void LogReloadEgressAddressUnchecked(ILogger logger, Exception exception, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reload of plugin instance {InstanceId} ({PluginTypeId}) could not verify its target before the stop; the start verifies it again.")]
    internal static partial void LogReloadTargetUnverified(ILogger logger, Exception exception, Guid instanceId, string pluginTypeId);
}

public sealed partial class PluginInstanceRecoveryHostedService(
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
                        LogRecoverySweepRequestedPreviouslyStranded(logger, recovered);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Recovery sweep requested {Count} previously-stranded plugin start(s).")]
    private static partial void LogRecoverySweepRequestedPreviouslyStranded(ILogger logger, int count);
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
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        return TimeSpan.FromSeconds(attempt >= 9 ? 300 : Math.Pow(2, attempt));
    }
}
