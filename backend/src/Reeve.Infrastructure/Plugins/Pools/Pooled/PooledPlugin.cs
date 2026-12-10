using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal class PooledPlugin : IReevePlugin, IPluginCapabilitySource, IPluginVersionFact
{
    public const string PoolNotRunningMessage = "The pool process that ran this plugin is not running.";

    public static readonly TimeSpan PoolComesUp = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan FirstDialWindow = ReconnectBackoff.DefaultMaxDelay + (2 * PoolHandshake.Timeout);

    private readonly string pluginTypeId;
    private readonly string assemblyPath;
    private readonly string? version;
    private readonly PluginDeclaration declared;
    private readonly IPooledTypeVerification verification;
    private readonly PluginAssemblyHashes hashes;
    private readonly IPoolFileOffers offers;
    private readonly IReadOnlyDictionary<string, string> config;
    private readonly IPluginHostServices host;
    private readonly IPoolReplicas replicas;
    private readonly IPoolAssignments assignments;
    private readonly PoolCalls calls;
    private readonly PooledBindings bindings;
    private readonly TimeProvider timeProvider;
    private readonly ILoggerFactory loggerFactory;
    private readonly PooledHandles handles;
    private readonly PoolEgressAccess egress;
    private readonly PooledHealth health;
    private readonly TimeSpan contractBound;
    private readonly int cacheMaxEntries;
    private volatile bool started;
    private volatile string? poolId;
    private volatile PooledBinding? startedBinding;
    private volatile Exposed? exposed;

    private static readonly InstanceFacts NoFacts = new(null, null, null, null, null, null);

    public PooledPlugin(
        Guid instanceId,
        string pluginTypeId,
        string assemblyPath,
        string? version,
        PluginDeclaration declared,
        IPooledTypeVerification verification,
        PluginAssemblyHashes hashes,
        IPoolFileOffers offers,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host,
        IPoolReplicas replicas,
        IPoolAssignments assignments,
        PoolCalls calls,
        PooledBindings bindings,
        TimeProvider timeProvider,
        PoolEgressAccess egress,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        PooledHandles handles,
        int cacheMaxEntries)
    {
        this.cacheMaxEntries = cacheMaxEntries;
        this.contractBound = contractBound;
        Budgets = budgets;
        InstanceId = instanceId;
        this.pluginTypeId = pluginTypeId;
        this.assemblyPath = assemblyPath;
        this.version = version;
        this.declared = declared;
        this.verification = verification;
        this.hashes = hashes;
        this.offers = offers;
        this.config = config;
        this.host = host;
        this.replicas = replicas;
        this.assignments = assignments;
        this.calls = calls;
        this.bindings = bindings;
        this.timeProvider = timeProvider;
        this.loggerFactory = loggerFactory;
        this.handles = handles;
        this.egress = egress;
        health = new PooledHealth(ReadHealthAsync, () => PooledCallFailures.PoolNotRunningText(PoolForFailures), timeProvider);
        Menu = new PooledMenu(ReadMenuAsync, loggerFactory.CreateLogger<PooledMenu>(), instanceId);
    }

    public Guid InstanceId { get; }

    internal string? PoolId => poolId;

    internal string PoolForFailures => poolId ?? assignments.PoolOf(pluginTypeId);

    internal string? AssignedElsewhere()
    {
        if (poolId is not { } bound)
        {
            return null;
        }

        var assigned = assignments.PoolOf(pluginTypeId);
        return string.Equals(assigned, bound, StringComparison.Ordinal) ? null : assigned;
    }

    internal Task HealthSettled => health.Settled;

    internal PooledMenu Menu { get; }

    internal TimeSpan ContractBound => contractBound;

    internal PooledCallBudgets Budgets { get; }

    internal InstanceFacts Facts => exposed?.Facts ?? NoFacts;

    internal TimeProvider TimeProvider => timeProvider;

    internal PooledBinding? Binding => exposed?.Binding;

    string? IPluginVersionFact.PluginVersion => exposed?.Facts.PluginVersion;

    internal bool Has(string contract) => exposed?.Contracts.Contains(contract) ?? false;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var (running, assemblySha256) = await VerifyTypeAsync(
            replicas, timeProvider, verification, hashes, pluginTypeId, assignments.PoolOf(pluginTypeId), version, assemblyPath, declared, cancellationToken).ConfigureAwait(false);
        var offer = await offers.ForAsync(running, pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
        poolId = running.PoolId;
        var replicaId = running.ReplicaId;
        var bound = new PooledBinding(PooledBindingKind.Instance, pluginTypeId, InstanceId, replicaId, host);
        var settings = egress.Open(bound, running.PoolId);
        startedBinding = bound;
        bound.BeginStart(cancellationToken);
        try
        {
            bindings.Bind(bound);
        }
        catch
        {
            try
            {
                egress.Close(bound);
            }
            finally
            {
                bindings.Unbind(bound);
            }

            throw;
        }

        try
        {
            var created = await InvokeAsync(
                replicaId,
                LifecycleTargets.Create,
                CreateRequest(bound, settings, assemblySha256, offer),
                PoolPluginJson.Default.CreateInstanceRequest,
                PoolPluginJson.Default.CreateInstanceResponse,
                PluginLifecycleCall.Budget,
                cancellationToken,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
            var contracts = ContractsOf(created.Capabilities);
            RequireFacts(contracts, created.Capabilities.Facts);
            started = true;
            var answer = await InvokeAsync(
                replicaId,
                LifecycleTargets.Start,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.StartInstanceResponse,
                PluginLifecycleCall.Budget,
                cancellationToken,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
            bound.EndStart();
            health.Prime(answer.Health);
            Menu.Prime(answer.Menu);
            exposed = Expose(created.Capabilities, contracts, bound);
        }
        catch
        {
            started = false;
            exposed = null;
            if (cancellationToken.IsCancellationRequested)
            {
                bindings.Unbind(bound);
                await TryDisposeRemoteAsync(replicaId).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await TryDisposeRemoteAsync(replicaId).ConfigureAwait(false);
                }
                finally
                {
                    bindings.Unbind(bound);
                }
            }

            throw;
        }
    }

    internal static async Task<(PoolReplica Replica, string AssemblySha256)> VerifyTypeAsync(
        IPoolReplicas replicas,
        TimeProvider timeProvider,
        IPooledTypeVerification verification,
        PluginAssemblyHashes hashes,
        string pluginTypeId,
        string poolId,
        string? version,
        string assemblyPath,
        PluginDeclaration declared,
        CancellationToken cancellationToken)
    {
        var running = StartWaitsFor(poolId)
            ? await WaitForDefaultPoolAsync(replicas, timeProvider, pluginTypeId, poolId, cancellationToken).ConfigureAwait(false)
            : replicas.TryGetLocal(poolId) ?? throw PooledCallFailures.PoolNotConnectedForStart(pluginTypeId, poolId);

        var assemblySha256 = await VerifyTypeInAsync(
            running, verification, hashes, pluginTypeId, version, assemblyPath, declared, cancellationToken).ConfigureAwait(false);
        return (running, assemblySha256);
    }

    internal static bool StartWaitsFor(string poolId) => !PoolIds.ConnectsFromOutside(poolId);

    private static async Task<PoolReplica> WaitForDefaultPoolAsync(
        IPoolReplicas replicas, TimeProvider timeProvider, string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(PoolComesUp, timeProvider);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            return await replicas.WaitForLocalAsync(poolId, waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunningForStart(pluginTypeId, poolId, PoolComesUp);
        }
    }

    internal static async Task<string> VerifyTypeInAsync(
        PoolReplica replica,
        IPooledTypeVerification verification,
        PluginAssemblyHashes hashes,
        string pluginTypeId,
        string? version,
        string assemblyPath,
        PluginDeclaration declared,
        CancellationToken cancellationToken)
    {
        var assemblySha256 = await hashes.OfAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        await verification.EnsureAsync(
            replica, new PooledTypeSource(pluginTypeId, version, assemblyPath, assemblySha256, declared), cancellationToken).ConfigureAwait(false);
        return assemblySha256;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (RunningOn() is not { } running)
        {
            return;
        }

        try
        {
            await InvokeAsync(
                running,
                LifecycleTargets.Stop,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                PluginLifecycleCall.Budget,
                cancellationToken,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        var running = RunningOn();
        started = false;
        exposed = null;
        try
        {
            if (running is not null)
            {
                await DisposeRemoteAsync(running.Value).ConfigureAwait(false);
            }
        }
        finally
        {
            if (startedBinding is { } current)
            {
                bindings.Unbind(current);
            }
        }
    }

    public PluginHealthReport GetHealth()
    {
        if (!started || startedBinding is not { } current)
        {
            return health.Current;
        }

        return calls.IsPublished(current.ReplicaId)
            ? health.Read()
            : new PluginHealthReport(PluginHealthStatus.Faulted, PooledCallFailures.PoolNotRunningText(PoolForFailures), timeProvider.GetUtcNow());
    }

    public T? TryGetCapability<T>()
        where T : class
    {
        if (exposed is not { } current)
        {
            return null;
        }

        object? capability = null;
        if (typeof(T) == typeof(IReevePlugin))
        {
            capability = this;
        }
        else if (typeof(T) == typeof(IInputPlugin))
        {
            capability = current.Input;
        }
        else if (typeof(T) == typeof(INotificationSink))
        {
            capability = current.Sink;
        }
        else if (typeof(T) == typeof(IOutputPlugin))
        {
            capability = current.Sink ?? (object?)current.Output;
        }
        else if (typeof(T) == typeof(IPeerCallHandler))
        {
            capability = current.Peer;
        }
        else if (typeof(T) == typeof(IPluginViewProvider))
        {
            capability = current.Views;
        }
        else if (typeof(T) == typeof(IPluginNavigationProvider))
        {
            capability = current.Navigation;
        }
        else if (typeof(T) == typeof(IPluginDiagnostics))
        {
            capability = current.Diagnostics;
        }
        else if (typeof(T) == typeof(IPluginDiagnosticsView))
        {
            capability = current.DiagnosticsView;
        }
        else if (typeof(T) == typeof(IDeviceSourceRemovalHandler))
        {
            capability = current.SourceRemoval;
        }
        else if (typeof(T) == typeof(IDiscoveryProvider))
        {
            capability = current.Discovery;
        }
        else if (typeof(T) == typeof(IDeviceOnboardingProvider))
        {
            capability = current.Onboarding;
        }
        else if (typeof(T) == typeof(IHttpEndpointPlugin))
        {
            capability = current.HttpEndpoint;
        }
        else if (typeof(T) == typeof(ICameraWebRtcSource))
        {
            capability = current.WebRtc;
        }
        else if (typeof(T) == typeof(ICameraMediaSource))
        {
            capability = current.CameraMedia;
        }
        else if (typeof(T) == typeof(ICameraPlaneIngestSource))
        {
            capability = current.PlaneIngest;
        }
        else if (typeof(T) == typeof(IAdapterTelemetryIngestor))
        {
            capability = current.Telemetry;
        }
        else if (typeof(T) == typeof(IAdapterDataFrameIngestor))
        {
            capability = current.DataFrames;
        }
        else if (typeof(T) == typeof(IAdapterObservationConsumer))
        {
            capability = current.Observation;
        }
        else if (typeof(T) == typeof(IAdapterObservationCheckpointSource))
        {
            capability = current.Checkpoints;
        }
        else if (typeof(T) == typeof(IPluginDrainable))
        {
            capability = current.Drain;
        }

        return capability as T;
    }

    internal async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken) =>
        await InvokeAsync(
            RunningOn() ?? throw PooledCallFailures.PoolNotRunning(PoolForFailures),
            target,
            request,
            requestInfo,
            responseInfo,
            deadline,
            cancellationToken,
            PoolOwners.Instance(InstanceId)).ConfigureAwait(false);

    private async Task<TResponse> InvokeAsync<TRequest, TResponse>(
        PoolReplicaId replicaId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken,
        string? owner = null,
        PoolCallClass callClass = PoolCallClass.Normal)
    {
        try
        {
            return await calls.CallAsync(replicaId, target, request, requestInfo, responseInfo, new PoolCallOptions(deadline, Owner: owner, Class: callClass), cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception, PoolForFailures);
        }
    }

    private PoolReplicaId? RunningOn() =>
        started && startedBinding is { } current && calls.IsPublished(current.ReplicaId) ? current.ReplicaId : null;

    private async Task TryDisposeRemoteAsync(PoolReplicaId replicaId)
    {
        try
        {
            await DisposeRemoteAsync(replicaId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PooledPluginCallException or TimeoutException)
        {
        }
    }

    private async Task DisposeRemoteAsync(PoolReplicaId replicaId)
    {
        try
        {
            await InvokeAsync(
                replicaId,
                LifecycleTargets.Dispose,
                new InstanceRef(InstanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                PluginLifecycleCall.Budget,
                CancellationToken.None,
                callClass: PoolCallClass.Urgent).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
        }
    }

    private async Task<PluginHealthReport> ReadHealthAsync() =>
        await calls.CallAsync(
            ((started ? startedBinding : null) ?? throw new PoolCallException(PoolCallCodes.SessionEnded, PooledCallFailures.PoolNotRunningText(PoolForFailures))).ReplicaId,
            LifecycleTargets.Health,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.PluginHealthReport,
            new PoolCallOptions(PoolDeadlines.Health, Class: PoolCallClass.Urgent),
            CancellationToken.None).ConfigureAwait(false);

    private CreateInstanceRequest CreateRequest(PooledBinding bound, PoolEgressSettings? settings, string assemblySha256, PoolFileOffer offer) =>
        new(
            InstanceId,
            bound.BindingId,
            config,
            ScopeGrants.From(pluginTypeId, offer.AssemblyPath, assemblySha256, host, PooledFacades.NamesHeldBy(host, PooledBindingKind.Instance), settings, cacheMaxEntries, offer.FilesDigest));

    private static HashSet<string> ContractsOf(InstanceCapabilities capabilities)
    {
        var contracts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in capabilities.Contracts)
        {
            if (!InstanceContracts.All.Contains(name))
            {
                throw PooledCallFailures.Malformed("The create answer's contract names hold a name this build does not know.");
            }

            if (!contracts.Add(name))
            {
                throw PooledCallFailures.Malformed("The create answer's contract names hold a name twice.");
            }
        }

        return contracts;
    }

    private static void RequireFacts(HashSet<string> contracts, InstanceFacts facts)
    {
        if (contracts.Contains(InstanceContracts.Discovery) && facts.DiscoveryProviderType is null)
        {
            throw PooledCallFailures.Malformed("The create answer lists the discovery contract without its provider type.");
        }

        if (contracts.Contains(InstanceContracts.Onboarding) && (facts.OnboardingKind is null || facts.OnboardingDisplayName is null))
        {
            throw PooledCallFailures.Malformed("The create answer lists the onboarding contract without its kind or display name.");
        }

        if (contracts.Contains(InstanceContracts.Observation))
        {
            RequireObservationFacts(facts);
        }
    }

    private static readonly int KnownTelemetryBits = Enum.GetValues<ObservedTelemetry>().Aggregate(0, (bits, value) => bits | (int)value);

    private static void RequireObservationFacts(InstanceFacts facts)
    {
        if (facts.ObservedDataKinds is null || facts.ObservedTelemetry is null)
        {
            throw PooledCallFailures.Malformed("The create answer lists the observation contract without its observed data kinds or observed telemetry.");
        }

        if (facts.ObservedDataKinds.Any(kind => kind is null || kind.Length > PoolCallLimits.MaxErrorMessageLength))
        {
            throw PooledCallFailures.Malformed("The create answer's observed data kinds hold a null kind or one over the length limit.");
        }

        if ((facts.ObservedTelemetry.Value & ~KnownTelemetryBits) != 0)
        {
            throw PooledCallFailures.Malformed("The create answer's observed telemetry holds a flag this build does not know.");
        }
    }

    private Task<InstanceMenu> ReadMenuAsync(CancellationToken cancellationToken) =>
        CallAsync(
            LifecycleTargets.Menu,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.InstanceMenu,
            PoolDeadlines.Call,
            cancellationToken);

    private Exposed Expose(InstanceCapabilities capabilities, HashSet<string> contracts, PooledBinding bound)
    {
        PooledNotificationSink? sink = contracts.Contains(InstanceContracts.NotificationSink) ? new PooledNotificationSink(this) : null;
        PooledOutputPlugin? output = contracts.Contains(InstanceContracts.Output) && sink is null ? new PooledOutputPlugin(this) : null;
        PooledInputPlugin? input = contracts.Contains(InstanceContracts.Input) ? new PooledInputPlugin(this, contracts) : null;
        PooledPeerCallHandler? peer = contracts.Contains(InstanceContracts.PeerCalls) ? new PooledPeerCallHandler(this) : null;
        var facts = new InstanceFacts(
            PoolCallLimits.CutMessage(capabilities.Facts.DiscoveryProviderType),
            PoolCallLimits.CutMessage(capabilities.Facts.OnboardingKind),
            PoolCallLimits.CutMessage(capabilities.Facts.OnboardingDisplayName),
            capabilities.Facts.ObservedDataKinds,
            capabilities.Facts.ObservedTelemetry,
            PoolCallLimits.CutMessage(capabilities.Facts.PluginVersion));
        return new Exposed(
            input,
            sink,
            output,
            peer,
            contracts.Contains(InstanceContracts.Views) ? new PooledViewProvider(this) : null,
            contracts.Contains(InstanceContracts.Navigation) ? new PooledNavigationProvider(this) : null,
            contracts.Contains(InstanceContracts.Diagnostics) ? new PooledDiagnostics(this) : null,
            contracts.Contains(InstanceContracts.DiagnosticsView) ? new PooledDiagnosticsView(this) : null,
            contracts.Contains(InstanceContracts.SourceRemoval) ? new PooledSourceRemovalHandler(this) : null,
            contracts.Contains(InstanceContracts.Discovery) ? new PooledDiscoveryProvider(this) : null,
            contracts.Contains(InstanceContracts.Onboarding) ? new PooledOnboardingProvider(this) : null,
            contracts.Contains(InstanceContracts.HttpEndpoint) ? new PooledHttpEndpoint(this) : null,
            contracts.Contains(InstanceContracts.CameraWebRtc) ? new PooledWebRtcSource(this, handles, loggerFactory) : null,
            contracts.Contains(InstanceContracts.CameraMedia) ? new PooledCameraMediaSource(this) : null,
            contracts.Contains(InstanceContracts.CameraPlaneIngest) ? new PooledPlaneIngestSource(this) : null,
            contracts.Contains(InstanceContracts.AdapterTelemetry) ? new PooledTelemetryIngestor(this) : null,
            contracts.Contains(InstanceContracts.AdapterDataFrames) ? new PooledDataFrameIngestor(this) : null,
            contracts.Contains(InstanceContracts.Observation) ? new PooledObservationConsumer(this, facts) : null,
            contracts.Contains(InstanceContracts.ObservationCheckpoints) ? new PooledCheckpointSource(this) : null,
            contracts.Contains(InstanceContracts.Drain) ? new PooledDrainable(this) : null,
            contracts,
            facts,
            bound);
    }

    private sealed record Exposed(
        PooledInputPlugin? Input,
        PooledNotificationSink? Sink,
        PooledOutputPlugin? Output,
        PooledPeerCallHandler? Peer,
        PooledViewProvider? Views,
        PooledNavigationProvider? Navigation,
        PooledDiagnostics? Diagnostics,
        PooledDiagnosticsView? DiagnosticsView,
        PooledSourceRemovalHandler? SourceRemoval,
        PooledDiscoveryProvider? Discovery,
        PooledOnboardingProvider? Onboarding,
        PooledHttpEndpoint? HttpEndpoint,
        PooledWebRtcSource? WebRtc,
        PooledCameraMediaSource? CameraMedia,
        PooledPlaneIngestSource? PlaneIngest,
        PooledTelemetryIngestor? Telemetry,
        PooledDataFrameIngestor? DataFrames,
        PooledObservationConsumer? Observation,
        PooledCheckpointSource? Checkpoints,
        PooledDrainable? Drain,
        IReadOnlySet<string> Contracts,
        InstanceFacts Facts,
        PooledBinding Binding);
}
