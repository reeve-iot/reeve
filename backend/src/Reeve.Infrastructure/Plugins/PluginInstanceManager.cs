using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Repairs;
using Reeve.Application.Versioning;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginPackaging;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins;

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
    IPluginInstanceRowStore instanceRows,
    TimeProvider timeProvider,
    Reeve.Infrastructure.Cluster.ReplicaEligibility eligibility,
    Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard generationGuard,
    PluginRuntimeRecords runtimeRecords,
    IPluginAssemblyPaths assemblyPaths,
    Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes pooledTypes,
    Reeve.Infrastructure.Plugins.Pools.IPooledCopyRule poolHostRule,
    Func<Reeve.Infrastructure.Plugins.Pools.Supervision.IRemotePlugins> remotePlugins,
    Reeve.Infrastructure.Plugins.Pools.Supervision.IPooledInstances pooledInstances,
    ISystemAlertBus? systemAlertBus = null,
    IHostApplicationLifetime? lifetime = null) : IPluginInstanceManager, IOutputPluginsByType, IRunningPluginPools, IPluginFaultSnapshot, IPluginInstanceRefusals
{
    internal const string PluginInstanceEntityType = "PluginInstance";

    internal static readonly TimeSpan DrainCaptureBudget = TimeSpan.FromSeconds(5);
    private CancellationToken StoppingToken => lifetime?.ApplicationStopping ?? CancellationToken.None;
    private readonly TimeProvider _timeProvider = timeProvider;

    private readonly ConcurrentDictionary<Guid, StandingFault> faultedPlugins = new();
    private readonly SecretReferenceWaitTracker secretWaits = new();
    private readonly ConcurrentDictionary<Guid, byte> refusedInstances = new();

    private readonly ConcurrentDictionary<Guid, (ActivationRemedy Remedy, string? Reason)> remedies = new();

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> lastStartedAtUtc = new();
    private readonly ConcurrentDictionary<Guid, int> restartCounts = new();
    private readonly ConcurrentDictionary<Guid, Reeve.Infrastructure.Plugins.Pools.Supervision.SupervisorState> supervisorStates = new();

    internal PluginRuntimeRecords RuntimeRecords => runtimeRecords;
    internal IServiceScopeFactory ScopeFactory => serviceScopeFactory;
    internal ISystemClock Clock => systemClock;
    internal ILoggerFactory LoggerFactory => loggerFactory;
    internal IPluginInstanceRowStore InstanceRows => instanceRows;
    internal Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard GenerationGuard => generationGuard;
    internal IPluginHostServicesFactory HostServicesFactory => hostServicesFactory;
    internal IPluginSystemUserResolver SystemUserResolver => systemUserResolver;
    internal ConcurrentDictionary<Guid, StandingFault> FaultedPlugins => faultedPlugins;
    internal ConcurrentDictionary<Guid, Reeve.Infrastructure.Plugins.Pools.Supervision.SupervisorState> SupervisorStates => supervisorStates;
    internal SecretReferenceWaitTracker SecretWaits => secretWaits;
    internal PluginWorkloadIngestionHooks WorkloadIngestion => new(serviceScopeFactory, logger);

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

    internal static readonly TimeSpan StartedWait = TimeSpan.FromSeconds(20);

    public async Task WhenStartedAsync(Guid instanceId, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (pooledInstances.ServesLiveType(pluginTypeId))
        {
            await pooledInstances.WhenStartedAsync(instanceId, StartedWait, cancellationToken).ConfigureAwait(false);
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
            pooledInstances.Ensure();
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
                    UnsettledPoolId = pooledInstances.PoolOf(instanceId),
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

    public bool IsSupervised(Guid instanceId) => pooledInstances.Owns(instanceId);

    internal Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection SelectNativeType(
        Guid instanceId, string pluginTypeId, string assemblyPath)
    {
        var selection = pooledTypes.FactoryAt(pluginTypeId, assemblyPath);
        if (selection is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused refusal)
        {
            logger.LogError(
                "Plugin instance {InstanceId} ({PluginTypeId}) NOT started ({Code}): {Problem}",
                instanceId, pluginTypeId, refusal.Code, refusal.Problem);
        }

        return selection;
    }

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

    internal PluginAssemblyPathSelection ResolveAssemblyPathAndPin(string pluginTypeId) => assemblyPaths.Resolve(pluginTypeId);

    internal static (string Code, string Reason) DescribeEntryRefusal(Reeve.Application.Versioning.PluginEntry.Refused refusal) =>
        (refusal.Reason, refusal.Describe());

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

    public IInputPlugin? GetInputPlugin(Guid instanceId) => RemoteCapability<IInputPlugin>(instanceId);

    public IDeviceEventSink? GetDeviceEventSink(Guid instanceId) => null;

    public bool IsInstanceRunning(Guid instanceId) => pooledInstances.IsRunning(instanceId);

    public IOutputPlugin? GetOutputPlugin(Guid instanceId) => RemoteCapability<IOutputPlugin>(instanceId);

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        [.. CapabilitiesOf<IOutputPlugin>(RemoteInstances())];

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPluginsOf(string pluginTypeId) =>
        [.. CapabilitiesOf<IOutputPlugin>(RemoteInstancesOf(pluginTypeId))];

    public IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances() =>
        [.. RemoteInstances()
            .Select(instance => (instance.InstanceId, instance.PluginTypeId, Handler: PluginCapabilities.Of<IPeerCallHandler>(instance.Plugin)))
            .Where(item => item.Handler is { ExposesPeerCalls: true })
            .Select(item => (item.InstanceId, item.PluginTypeId, item.Handler!))];

    public IReadOnlyCollection<IDiscoveryProvider> GetDiscoveryProviders() =>
        [.. CapabilitiesOf<IDiscoveryProvider>(RemoteInstances()).Select(item => item.Plugin)];

    public IReadOnlyCollection<IDeviceOnboardingProvider> GetOnboardingProviders() =>
        [.. CapabilitiesOf<IDeviceOnboardingProvider>(RemoteInstances()).Select(item => item.Plugin)];

    public PluginHealthReport GetHealth(Guid instanceId)
    {
        if (secretWaits.TryGet(instanceId, out var waiting))
            return new PluginHealthReport(PluginHealthStatus.Degraded, waiting.Reason, systemClock.UtcNow);
        if (faultedPlugins.TryGetValue(instanceId, out var fault))
            return new PluginHealthReport(PluginHealthStatus.Faulted, fault.ErrorMessage, systemClock.UtcNow);
        return pooledInstances.HealthOf(instanceId)
            ?? new PluginHealthReport(PluginHealthStatus.Unknown, "Instance is not running.", systemClock.UtcNow);
    }

    public string? GetPluginTypeId(Guid instanceId) => RemoteOf(instanceId)?.PluginTypeId;

    public IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId) =>
        [.. RemoteInstancesOf(pluginTypeId).Select(instance => instance.InstanceId)];

    IReadOnlyDictionary<Guid, string> IRunningPluginPools.RunningPools()
    {
        Dictionary<Guid, string> running = [];
        foreach (var (instanceId, _, poolId) in pooledInstances.Running())
        {
            running[instanceId] = poolId;
        }

        return running;
    }

    IReadOnlyList<FaultedPluginStatus> IPluginFaultSnapshot.Faulted() =>
        CopyStandingFaults().Select(fault => new FaultedPluginStatus(fault.InstanceId, fault.PluginTypeId, fault.Message)).ToArray();

    IReadOnlyList<StandingPluginFault> IPluginFaultSnapshot.StandingFaults() => CopyStandingFaults();

    private StandingPluginFault[] CopyStandingFaults() =>
        faultedPlugins.Where(entry => !secretWaits.TryGet(entry.Key, out _))
            .Select(entry => new StandingPluginFault(entry.Key, entry.Value.PluginTypeId, entry.Value.ErrorMessage, entry.Value.AwayPoolId))
            .OrderBy(fault => fault.InstanceId).ToArray();

    IReadOnlyList<SecretWaitStatus> IPluginFaultSnapshot.WaitingForSecret() => secretWaits.Snapshot()
        .Select(entry => new SecretWaitStatus(entry.Key, entry.Value.Reason)).OrderBy(wait => wait.InstanceId).ToArray();

    Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthAsync(CancellationToken cancellationToken) =>
        Task.FromResult(HealthOfInstances(KnownInstanceIds()));

    Task<IReadOnlyList<PluginInstanceHealthStatus>> IPluginFaultSnapshot.HealthOfAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken) =>
        Task.FromResult(HealthOfInstances(KnownInstanceIds().Where(instanceIds.Contains)));

    private IReadOnlyList<PluginInstanceHealthStatus> HealthOfInstances(IEnumerable<Guid> instanceIds) =>
        [.. instanceIds.Order().Select(HealthStatusOf)];

    private PluginInstanceHealthStatus HealthStatusOf(Guid instanceId)
    {
        var report = GetHealth(instanceId);
        return new PluginInstanceHealthStatus(
            instanceId, report.Status.ToString(), report.Message,
            supervisorStates.TryGetValue(instanceId, out var state) ? state.ToString() : null);
    }

    private IEnumerable<Guid> KnownInstanceIds() =>
        faultedPlugins.Keys
            .Concat(secretWaits.Snapshot().Select(entry => entry.Key))
            .Concat(SupervisorStates.Keys)
            .Concat(pooledInstances.Running().Select(running => running.InstanceId))
            .Distinct();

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

    public IReevePlugin? GetPlugin(Guid instanceId) => RemoteOf(instanceId)?.Plugin;

    public PluginIncarnation? GetPluginIncarnation(Guid instanceId) =>
        RemoteOf(instanceId)?.Plugin is { } plugin
            ? new PluginIncarnation(plugin, (plugin as Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance)?.Incarnation ?? 0)
            : null;

    public IHttpEndpointPlugin? GetRunningEndpointPlugin(string pluginTypeId) =>
        RemoteInstances()
            .Where(remote => remote.HttpEndpoints && string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            .Select(remote => PluginCapabilities.Of<IHttpEndpointPlugin>(remote.Plugin))
            .FirstOrDefault(endpoint => endpoint is not null);

    public PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId)
    {
        var report = GetHealth(instanceId);
        var hasStart = lastStartedAtUtc.TryGetValue(instanceId, out var startedAt);
        var restartCount = restartCounts.TryGetValue(instanceId, out var count) ? count : 0;

        var fault = faultedPlugins.TryGetValue(instanceId, out var standing) ? standing : (StandingFault?)null;
        var waiting = secretWaits.TryGet(instanceId, out var secretWait) ? secretWait : null;

        return new PluginRuntimeHealthSnapshot(
            CurrentHealth: report.Status,
            HealthMessage: report.Message,
            LastStartedAtUtc: hasStart ? startedAt : null,
            RestartCount: restartCount,
            FaultedReason: fault?.ErrorMessage,
            AssemblyPath: null,
            PluginTypeId: GetPluginTypeId(instanceId) ?? fault?.PluginTypeId,
            WaitingForSecret: waiting is not null,
            SecretWaitReason: waiting?.Reason);
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: type '{PluginTypeId}' is registration-only (e.g. a workflow-block provider) and has no runnable instance; skipping start.")]
    internal static partial void LogSkippedRegistrationOnlyType(ILogger logger, Guid instanceId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Asking the sessions of plugin instance {InstanceId} to resend their state failed.")]
    private static partial void LogSessionResyncFailed(ILogger logger, Exception exception, Guid instanceId);
}
