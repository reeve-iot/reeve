using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Tests.Shared;

internal static class TestWorkflowEngine
{
    public static WorkflowEngine Create(
        IServiceScopeFactory scopeFactory,
        WorkflowBlockRegistry blockRegistry,
        ILoggerFactory loggerFactory,
        DomainMetrics domainMetrics,
        IWorkflowExecutionNotifier executionNotifier,
        IOptions<WorkflowOptions> workflowOptions,
        IHelperResolver? helperResolver = null,
        ISafeModeState? safeModeState = null,
        IWorkflowRunStateStore? runState = null,
        IWorkflowDebugSessions? debugSessions = null,
        IWorkflowSuspensionStore? suspensions = null,
        IWorkflowRunLockProvider? runLock = null,
        IWorkflowRunSlotGate? slotGate = null,
        bool isMultiReplica = false,
        IWorkflowFireDedup? fireDedup = null,
        IWorkflowRestartGenerations? restartGenerations = null,
        IWorkflowClusterSignal? clusterSignal = null,
        IWorkflowRunScopeFactory? runScopes = null,
        IWorkflowSuspensionService? suspensionService = null,
        bool answerUnnamedClusterSeams = true,
        IWorkflowAuditSink? auditSink = null,
        CancellationToken hostStopping = default,
        bool handOverRunsOnStop = false,
        ReeveWorkflow.Core.Execution.IWorkflowBlocks? compilerBlocks = null,
        TimeProvider? timeProvider = null) =>
        Create(
            scopeFactory, blockRegistry, loggerFactory,
            new ReeveWorkflowMetrics(domainMetrics), executionNotifier, workflowOptions,
            helperResolver,
            safeModeState == null ? null : new ReeveWorkflowExecutionGate(safeModeState, NeverHeld.Instance),
            runState, debugSessions, suspensions, runLock, slotGate, isMultiReplica, fireDedup,
            restartGenerations, clusterSignal, runScopes, suspensionService, answerUnnamedClusterSeams, auditSink,
            hostStopping, handOverRunsOnStop, compilerBlocks, timeProvider);

    public static WorkflowEngine Create(
        IServiceScopeFactory scopeFactory,
        WorkflowBlockRegistry blockRegistry,
        ILoggerFactory loggerFactory,
        IWorkflowMetrics metrics,
        IWorkflowNodeObserver nodeObserver,
        IOptions<WorkflowOptions> workflowOptions,
        IHelperResolver? helperResolver = null,
        IWorkflowExecutionGate? executionGate = null,
        IWorkflowRunStateStore? runState = null,
        IWorkflowDebugSessions? debugSessions = null,
        IWorkflowSuspensionStore? suspensions = null,
        IWorkflowRunLockProvider? runLock = null,
        IWorkflowRunSlotGate? slotGate = null,
        bool isMultiReplica = false,
        IWorkflowFireDedup? fireDedup = null,
        IWorkflowRestartGenerations? restartGenerations = null,
        IWorkflowClusterSignal? clusterSignal = null,
        IWorkflowRunScopeFactory? runScopes = null,
        IWorkflowSuspensionService? suspensionService = null,
        bool answerUnnamedClusterSeams = true,
        IWorkflowAuditSink? auditSink = null,
        CancellationToken hostStopping = default,
        bool handOverRunsOnStop = false,
        ReeveWorkflow.Core.Execution.IWorkflowBlocks? compilerBlocks = null,
        TimeProvider? timeProvider = null)
    {
        var replicaId = ReplicaIdOf(workflowOptions);
        var fillCluster = isMultiReplica && answerUnnamedClusterSeams;

        return new WorkflowEngine(
            Seams(
                scopeFactory, blockRegistry, loggerFactory, metrics, nodeObserver, workflowOptions,
                helperResolver, executionGate, runState, debugSessions,
                SuspensionsFrom(scopeFactory, suspensions, suspensionService),
                runLock ?? PermissiveRunLock(fillCluster),
                slotGate ?? PermissiveSlotGate(fillCluster),
                fireDedup ?? PermissiveFireDedup(fillCluster),
                restartGenerations ?? PermissiveRestartGenerations(fillCluster),
                clusterSignal, runScopes, replicaId, auditSink, hostStopping, compilerBlocks: compilerBlocks),
            Settings(workflowOptions, replicaId, isMultiReplica, handOverRunsOnStop, timeProvider),
            loggerFactory);
    }

    public static WorkflowRunResumer Resumer(
        IServiceScopeFactory scopeFactory,
        WorkflowBlockRegistry blockRegistry,
        ILoggerFactory loggerFactory,
        DomainMetrics domainMetrics,
        IWorkflowExecutionNotifier executionNotifier,
        IOptions<WorkflowOptions> workflowOptions,
        IHelperResolver? helperResolver = null,
        ISafeModeState? safeModeState = null,
        IWorkflowRunStateStore? runState = null,
        IWorkflowSuspensionStore? suspensions = null,
        IWorkflowRunScopeFactory? runScopes = null,
        IWorkflowSuspensionService? suspensionService = null,
        IWorkflowAuditSink? auditSink = null,
        IWorkflowRunCoordinatorPool? coordinators = null) =>
        Resumer(
            scopeFactory, blockRegistry, loggerFactory,
            new ReeveWorkflowMetrics(domainMetrics), executionNotifier, workflowOptions,
            helperResolver,
            safeModeState == null ? null : new ReeveWorkflowExecutionGate(safeModeState, NeverHeld.Instance),
            runState, suspensions, runScopes, suspensionService, auditSink, coordinators);

    public static WorkflowRunResumer Resumer(
        IServiceScopeFactory scopeFactory,
        WorkflowBlockRegistry blockRegistry,
        ILoggerFactory loggerFactory,
        IWorkflowMetrics metrics,
        IWorkflowNodeObserver nodeObserver,
        IOptions<WorkflowOptions> workflowOptions,
        IHelperResolver? helperResolver = null,
        IWorkflowExecutionGate? executionGate = null,
        IWorkflowRunStateStore? runState = null,
        IWorkflowSuspensionStore? suspensions = null,
        IWorkflowRunScopeFactory? runScopes = null,
        IWorkflowSuspensionService? suspensionService = null,
        IWorkflowAuditSink? auditSink = null,
        IWorkflowRunCoordinatorPool? coordinators = null,
        bool readsWorkflows = true)
    {
        var replicaId = ReplicaIdOf(workflowOptions);
        var seams = Seams(
            scopeFactory, blockRegistry, loggerFactory, metrics, nodeObserver, workflowOptions,
            helperResolver, executionGate, runState, debugSessions: null,
            SuspensionsFrom(scopeFactory, suspensions, suspensionService),
            runLock: null, slotGate: null, fireDedup: null, restartGenerations: null, clusterSignal: null,
            runScopes, replicaId, auditSink, hostStopping: default, readsWorkflows: readsWorkflows);

        var settings = Settings(workflowOptions, replicaId, isMultiReplica: false);

        return new WorkflowRunResumer(
            seams.RunScopes,
            new WorkflowGraphExecutor(
                seams.Blocks, loggerFactory, seams.Metrics, seams.NodeObserver,
                seams.HelperResolver ?? NullHelperResolver.Instance,
                WorkflowGraphExecutorOptions.For(settings),
                activitySource: null,
                sandbox: seams.BlockSandbox,
                transitions: new WorkflowTransitionRecorder(
                    seams.RunStateStore,
                    NullLogger.Instance,
                    new WorkflowTransitionOptions
                    {
                        ReplicaId = replicaId,
                        AuditTransitions = settings.AuditTransitions
                    },
                    seams.AuditSink),
                sleepRunner: seams.RunStateStore is null
                    ? null
                    : new WorkflowSleepRunner(
                        seams.RunStateStore,
                        NullLogger.Instance,
                        new WorkflowSleepOptions
                        {
                            CancellationPollInterval = settings.SleepPollInterval,
                            ReplicaId = replicaId,
                            TimeProvider = settings.TimeProvider
                        })),
            seams.ExecutionGate,
            seams.Metrics,
            NullLogger.Instance,
            new WorkflowResumeOptions
            {
                TraceMode = workflowOptions.Value.TraceMode,
                MaxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes,
                ReplicaId = replicaId,
                ParkSleepWhenAtLeast = settings.ParkSleepWhenAtLeast
            },
            seams.Compiler,
            seams.RunStateStore,
            seams.SuspensionStore,
            coordinators);
    }

    public static WorkflowRunResumer InertResumer(IWorkflowRunScopeFactory? runScopes = null) =>
        Resumer(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new WorkflowBlockRegistry([], []),
            NullLoggerFactory.Instance,
            new NullWorkflowMetrics(),
            new NullWorkflowNodeObserver(),
            Options.Create(new WorkflowOptions()),
            runScopes: runScopes,
            readsWorkflows: false);

    private static IWorkflowSuspensionStore? SuspensionsFrom(
        IServiceScopeFactory scopeFactory,
        IWorkflowSuspensionStore? suspensions,
        IWorkflowSuspensionService? suspensionService) =>
        suspensions ?? (suspensionService == null
            ? null
            : new ReeveWorkflowSuspensionStore(
                suspensionService,
                new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionStore(
                    scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All)));

    private static WorkflowEngineSeams Seams(
        IServiceScopeFactory scopeFactory,
        WorkflowBlockRegistry blockRegistry,
        ILoggerFactory loggerFactory,
        IWorkflowMetrics metrics,
        IWorkflowNodeObserver nodeObserver,
        IOptions<WorkflowOptions> workflowOptions,
        IHelperResolver? helperResolver,
        IWorkflowExecutionGate? executionGate,
        IWorkflowRunStateStore? runState,
        IWorkflowDebugSessions? debugSessions,
        IWorkflowSuspensionStore? suspensions,
        IWorkflowRunLockProvider? runLock,
        IWorkflowRunSlotGate? slotGate,
        IWorkflowFireDedup? fireDedup,
        IWorkflowRestartGenerations? restartGenerations,
        IWorkflowClusterSignal? clusterSignal,
        IWorkflowRunScopeFactory? runScopes,
        string replicaId,
        IWorkflowAuditSink? auditSink,
        CancellationToken hostStopping,
        bool readsWorkflows = true,
        ReeveWorkflow.Core.Execution.IWorkflowBlocks? compilerBlocks = null)
    {
        var scopes = runScopes ?? new EfWorkflowRunScopeFactory(scopeFactory);
        return new WorkflowEngineSeams
        {
            HostStopping = hostStopping,
            AuditSink = auditSink,
            RunScopes = scopes,
            Blocks = blockRegistry,
            Compiler = readsWorkflows
                ? new WorkflowCompilationService(compilerBlocks ?? blockRegistry, scopes, HostCompilationOptionsFor(helperResolver))
                : CompilerOver(blockRegistry),
            ExecutionGate = executionGate ?? new ReeveWorkflowExecutionGate(new SafeModeState(false, null), NeverHeld.Instance),
            Metrics = metrics,
            NodeObserver = nodeObserver,
            BlockSandbox = new ReeveWorkflowBlockSandbox(loggerFactory),
            HelperResolver = helperResolver,
            RunStateStore = runState,
            SuspensionStore = suspensions,
            DebugSessions = debugSessions,
            FireDedup = fireDedup,
            RunSlotGate = slotGate,
            RunLockProvider = runLock,
            RestartGenerations = restartGenerations,
            ClusterSignal = clusterSignal
        };
    }

    private static WorkflowEngineSettings Settings(
        IOptions<WorkflowOptions> workflowOptions, string replicaId, bool isMultiReplica,
        bool handOverRunsOnStop = false, TimeProvider? timeProvider = null) =>
        new()
        {
            TimeProvider = timeProvider,
            HandOverRunsOnStop = handOverRunsOnStop,
            RecoveryReentersRuns = true,
            TraceMode = workflowOptions.Value.TraceMode,
            MaxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes,
            ReplicaId = replicaId,
            IsMultiReplica = isMultiReplica,
            LoggerCategory = Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory,
            AuditTransitions = workflowOptions.Value.Engine.AuditTransitions,
            DurableSleepBlockTypeIds = ["WaitForDuration"],
            SleepPollInterval = TimeSpan.FromSeconds(workflowOptions.Value.Engine.CancellationPollSeconds),
            ResolveTimeZone = (services, cancellationToken) =>
                Task.FromResult(ReeveHomeTimeZone.Resolve(new Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider(), NullLogger.Instance)),
            DefaultContainerTimeoutSeconds = workflowOptions.Value.Engine.ContainerTimeoutSeconds,
            RetryOnlyIdempotentBlocks = workflowOptions.Value.Engine.RetryOnlyIdempotentBlocks,
            FireDedupWindow = TimeSpan.FromSeconds(workflowOptions.Value.Engine.FireDedupWindowSeconds),
            TimeZone = new ReeveWorkflow.EntityFrameworkCore.WorkflowHostDefaultsOptions().TimeZone,
            RestartCancelChannel = Reeve.Application.Abstractions.ClusterChannels.WorkflowRestartCancel,
            ParkSleepWhenAtLeast = workflowOptions.Value.Engine.DurableSleepParkWhenAtLeastSeconds is { } parkSeconds
                ? TimeSpan.FromSeconds(parkSeconds)
                : null,
            MaxSuspendPayloadBytes = Reeve.Infrastructure.Automations.WorkflowSuspensionService.MaxPayloadBytes,
            ExpressionNamespaces = [Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.Trigger]
        };

    private static string ReplicaIdOf(IOptions<WorkflowOptions> workflowOptions) =>
        workflowOptions.Value.Engine.ReplicaId is { Length: > 0 } configured
            ? configured
            : $"{Environment.MachineName}-engine-{Guid.NewGuid():N}";

    private static IWorkflowRunSlotGate? PermissiveSlotGate(bool fill) => fill ? new AlwaysFreeSlotGate() : null;

    private static IWorkflowRunLockProvider? PermissiveRunLock(bool fill) =>
        fill ? new AlwaysGrantedRunLockProvider() : null;

    private static IWorkflowFireDedup? PermissiveFireDedup(bool fill) => fill ? new AlwaysNewFireDedup() : null;

    private static IWorkflowRestartGenerations? PermissiveRestartGenerations(bool fill) =>
        fill ? new InProcessRestartGenerations() : null;

    private sealed class AlwaysFreeSlotGate : IWorkflowRunSlotGate
    {
        public Task<bool> TryAcquireAsync(
            Guid workflowId, string slotToken, int maxConcurrent, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task ReleaseAsync(Guid workflowId, string slotToken) => Task.CompletedTask;
    }

    private sealed class AlwaysGrantedRunLockProvider : IWorkflowRunLockProvider
    {
        public Task<IWorkflowRunLock?> TryAcquireAsync(
            string lockKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IWorkflowRunLock?>(new GrantedLock());

        private sealed class GrantedLock : IWorkflowRunLock
        {
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class AlwaysNewFireDedup : IWorkflowFireDedup
    {
        public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public string Fingerprint(string fireKey) => "test";
    }

    public static WorkflowCompilationService CompilerOver(WorkflowDbContext context, IWorkflowBlocks blocks) =>
        new(blocks, new CompilerScopes(new EfWorkflowStore(context)), HostCompilationOptions);

    public static WorkflowCompilationService CompilerOver(IWorkflowBlocks blocks) =>
        new(blocks, CompileOnlyScopes, HostCompilationOptions);

    public static WorkflowCompilationService Compiler(
        IServiceScopeFactory scopeFactory, IWorkflowBlocks blocks, IHelperResolver? helperResolver = null) =>
        new(blocks, new EfWorkflowRunScopeFactory(scopeFactory), HostCompilationOptionsFor(helperResolver));

    private static CompilationOptions HostCompilationOptions { get; } = HostCompilationOptionsFor(null);

    private static CompilationOptions HostCompilationOptionsFor(IHelperResolver? helperResolver) =>
        new()
        {
            NamespaceRegistrations = Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All,
            TypeRegistry = TestTypeRegistry.Create(),
            HelperResolver = helperResolver ?? NullHelperResolver.Instance,
        };

    public static IWorkflowRunScopeFactory CompileOnlyScopes { get; } = new CompilerScopes(new NoWorkflows());

    /// <summary>An <see cref="IWorkflowAuthorization"/> that grants no capability and keeps the library's own rule for
    /// which workflows a principal may reference (only its own), as Reeve's <c>ReeveWorkflowAuthorization</c> does. A
    /// substitute cannot stand in here: it would answer that default interface method too, with <c>false</c>, and so
    /// leave every sub-workflow callee out of a run's manifest.</summary>
    public static IWorkflowAuthorization NoCapabilities { get; } = new OwnWorkflowsAuthorization(refuseCapabilities: false);

    private sealed class OwnWorkflowsAuthorization(bool refuseCapabilities) : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) =>
            refuseCapabilities
                ? throw new NotSupportedException($"This scope serves a compile only; nothing here answers capability '{capability}'.")
                : Task.FromResult(false);
    }

    private sealed class CompilerScopes(IWorkflowStore store) : IWorkflowRunScopeFactory
    {
        private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

        public IWorkflowRunScope CreateScope() => new Scope(store);

        private sealed class Scope(IWorkflowStore store) : IWorkflowRunScope
        {
            public IServiceProvider Services => NoServices;

            public IWorkflowStore Store => store;

            public IWorkflowRunJournal Journal => throw Refused(nameof(Journal));

            public IWorkflowAuditSink Audit => throw Refused(nameof(Audit));

            // A compile asks only whether the root's owner may reference a callee; it never asks for a capability.
            public IWorkflowAuthorization Authorization { get; } = new OwnWorkflowsAuthorization(refuseCapabilities: true);

            public void Dispose()
            {
            }

            private static NotSupportedException Refused(string member) =>
                new($"This scope serves a compile only; nothing here answers {member}.");
        }
    }

    private sealed class NoWorkflows : IWorkflowStore
    {
        public Task<ReeveWorkflow.Core.Model.Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) =>
            throw Refused();

        public Task<ReeveWorkflow.Core.Model.WorkflowVersion?> LoadVersionAsync(
            Guid versionId, CancellationToken cancellationToken) => throw Refused();

        public Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(
            Guid workflowId, CancellationToken cancellationToken) => throw Refused();

        private static NotSupportedException Refused() =>
            new("This compiler has no workflow store; a definition that calls another workflow needs one.");
    }
}

internal sealed class NeverHeld : IWorkflowBootHold
{
    public static readonly NeverHeld Instance = new();

    public bool IsHolding => false;
}
