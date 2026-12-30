using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Application.Automations;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class PlaceRecorder
{
    private readonly ConcurrentQueue<Guid> released = new();

    public IReadOnlyCollection<Guid> Released => released;

    public void Record(Guid workflowId) => released.Enqueue(workflowId);
}

internal sealed class RecordingWorkflowGrain(PlaceRecorder places) : Grain, IWorkflowGrain
{
    public Task PlaceReleased() => throw new NotSupportedException();

    public Task Released(Guid executionId, long releasedRevision)
    {
        places.Record(this.GetPrimaryKey());
        return Task.CompletedTask;
    }

    public Task DebuggerAttached(Guid executionId) => throw new NotSupportedException();

    public Task<WorkflowStartAnswer> Start(WorkflowRunStart start) => throw new NotSupportedException();

    public Task<WorkflowStartAnswer> Placed(Guid executionId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task Reconcile() => throw new NotSupportedException();

    public Task<WorkflowCancelAnswer> Cancel(Guid executionId) => throw new NotSupportedException();
}

internal sealed class LeafHold(bool honorsCancellation)
{
    private readonly TaskCompletionSource<string> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> Entered => entered.Task;

    public bool IsReleased => released.Task.IsCompleted;

    public void Release() => released.TrySetResult();

    public Task WaitAsync(string silo, CancellationToken cancellationToken)
    {
        entered.TrySetResult(silo);
        return honorsCancellation ? released.Task.WaitAsync(cancellationToken) : released.Task;
    }
}

internal sealed class LeafBoard
{
    private readonly ConcurrentQueue<(string Silo, string Node)> executions = new();
    private readonly ConcurrentDictionary<string, LeafHold> holds = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<LeafHold> all = [];

    private readonly ConcurrentQueue<string> resumed = new();

    public IReadOnlyList<(string Silo, string Node)> Executions => [.. executions];

    public IReadOnlyCollection<string> Resumed => resumed;

    public static IReadOnlyCollection<BlockPortDefinition> Ports { get; } = [new("Text", "Text", PortValueType.String, IsRequired: false)];

    public string? Text { get; set; }

    public IReadOnlyDictionary<string, object?> Outputs =>
        Text is { } text ? new Dictionary<string, object?> { ["Text"] = text } : new Dictionary<string, object?>();

    public void Resume(JsonElement outcome) => resumed.Enqueue(outcome.GetRawText());

    private readonly ConcurrentDictionary<string, bool> failing = new(StringComparer.Ordinal);

    public int CountOf(string node) => executions.Count(execution => execution.Node == node);

    public void Fail(string node) => failing[node] = true;

    public LeafHold HoldFirst(string node, bool honorsCancellation)
    {
        var hold = new LeafHold(honorsCancellation);
        holds[node] = hold;
        all.Add(hold);
        return hold;
    }

    public void ReleaseAll()
    {
        foreach (var hold in all)
        {
            hold.Release();
        }
    }

    public Task ExecuteAsync(string silo, string node, CancellationToken cancellationToken)
    {
        executions.Enqueue((silo, node));
        if (failing.ContainsKey(node))
        {
            throw new InvalidOperationException("the probe failed");
        }

        return holds.TryRemove(node, out var hold) ? hold.WaitAsync(silo, cancellationToken) : Task.CompletedTask;
    }
}

internal sealed class ProbeLeafBlock(string typeId, string silo, LeafBoard board) : IPluginScopedBlockFactory, IWorkflowBlockPlugin
{
    public const string TypeId = "probe";

    public const string LateTypeId = "late";

    public const string LateOwner = "test.late";

    public string OwnerPluginTypeId => LateOwner;

    public Reeve.PluginAbstractions.PluginManifestPermissions RequestedFallback => Reeve.PluginAbstractions.PluginManifestPermissions.Empty;

    public string BlockTypeId => typeId;

    public string DisplayName => typeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => LeafBoard.Ports;

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return board.Outputs;
    }
}

internal sealed class HostProbeBlock(string silo, LeafBoard board) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public string BlockTypeId => ProbeLeafBlock.TypeId;

    public string DisplayName => ProbeLeafBlock.TypeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => LeafBoard.Ports;

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return board.Outputs;
    }
}

internal sealed class CheckedWaitBlock(string typeId, string? itemType, string silo, LeafBoard board)
    : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public const string FlagAndNumber = "checked-wait-flag";

    public const string TextAndNumber = "checked-wait-text";

    public const string Unchecked = "unchecked-wait";

    public const string Predicate = "Predicate";

    public string BlockTypeId => typeId;

    public string DisplayName => typeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public bool CanSuspend => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new(Predicate, Predicate, PortValueType.OfDeclaration("Expression<Boolean>"), false)
        {
            ScopeVariables = itemType is null
                ? []
                : [new ExpressionScopeVariable("item", itemType), new ExpressionScopeVariable("value", "Int")],
        },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return WorkflowLeafAnswer.Wait(new WorkflowWaitTrigger(["k"], itemType is null ? null : new WorkflowWaitCheck(Predicate), null, null));
    }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context)
    {
        board.Resume(outcome);
        return new Dictionary<string, object?>();
    }
}

internal sealed class SegmentScopes
{
    private readonly ConcurrentQueue<SegmentMarker> opened = new();

    public int Opened => opened.Count;

    public int Open => opened.Count(marker => !marker.Disposed);

    public void Add(SegmentMarker marker) => opened.Enqueue(marker);
}

internal sealed class SegmentMarker : IDisposable
{
    public SegmentMarker(SegmentScopes scopes) => scopes.Add(this);

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

internal sealed class SegmentSandbox : IWorkflowBlockSandbox
{
    public Task<WorkflowBlockSandbox?> SandboxAsync(IWorkflowBlockFactory factory, IServiceProvider services, CancellationToken cancellationToken)
    {
        services.GetRequiredService<SegmentMarker>();
        return Task.FromResult<WorkflowBlockSandbox?>(null);
    }
}

internal sealed class CountingBlocks(IWorkflowBlocks inner, ConcurrentDictionary<string, int> missing) : IWorkflowBlocks
{
    public IWorkflowBlockFactory? Find(string blockTypeId)
    {
        var factory = inner.Find(blockTypeId);
        if (factory is null)
        {
            missing.AddOrUpdate(blockTypeId, 1, (_, count) => count + 1);
        }

        return factory;
    }

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => inner.GetAll();

    public bool ContainsPrivilegedBlock(string? definitionJson) => inner.ContainsPrivilegedBlock(definitionJson);

    public bool ContainsPrivilegedBlock(IReadOnlySet<string> blockTypeIds) => inner.ContainsPrivilegedBlock(blockTypeIds);

    public string Generation => inner.Generation;
}

internal sealed class PrivilegedProbeBlock(string silo, LeafBoard board) : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string TypeId = "privileged";

    public string BlockTypeId => TypeId;

    public string DisplayName => TypeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public bool IsPrivileged => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return new Dictionary<string, object?>();
    }
}

internal sealed class RunMeter
{
    private readonly ConcurrentDictionary<string, int> executing = new();
    private readonly ConcurrentDictionary<string, int> raised = new();
    private readonly ConcurrentQueue<(string Silo, string Status, double Seconds)> finished = new();

    public int Executing => executing.Values.Sum();

    public IReadOnlyList<(string Silo, string Status, double Seconds)> Finished => [.. finished];

    public int ExecutingOn(string silo) => executing.GetValueOrDefault(silo);

    public int RaisedOn(string silo) => raised.GetValueOrDefault(silo);

    public IWorkflowRunMetrics For(string silo) => new Silo(this, silo);

    private sealed class Silo(RunMeter meter, string name) : IWorkflowRunMetrics
    {
        public void RunStartedExecuting()
        {
            meter.executing.AddOrUpdate(name, 1, (_, count) => count + 1);
            meter.raised.AddOrUpdate(name, 1, (_, count) => count + 1);
        }

        public void RunStoppedExecuting() => meter.executing.AddOrUpdate(name, -1, (_, count) => count - 1);

        public void RunFinished(string status, double durationSeconds) => meter.finished.Enqueue((name, status, durationSeconds));

        public void NodeFailed(string blockType, string policy, bool caught, string exceptionType)
        {
        }
    }
}

internal sealed class PermissionBook : IWorkflowAuthorization
{
    private readonly ConcurrentDictionary<Guid, bool> revoked = new();

    public bool Shared { get; set; }

    public void Revoke(Guid principalId) => revoked[principalId] = true;

    public Task<bool> MayReferenceWorkflowAsync(Guid principalId, Workflow workflow, CancellationToken cancellationToken = default) =>
        Task.FromResult(Shared || workflow.CreatedByUserId == principalId);

    public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) =>
        Task.FromResult(!revoked.ContainsKey(principalId));
}

internal sealed class LiveViewBook : IWorkflowExecutionNotifier
{
    private readonly ConcurrentQueue<(Guid WorkflowId, Guid ExecutionId, string Said)> told = new();

    public Exception? Fault { get; set; }

    private readonly SemaphoreSlim arrived = new(0);

    public IReadOnlyList<(Guid WorkflowId, Guid ExecutionId, string Said)> Told => [.. told];

    public async Task ToldAsync(int count, TimeSpan patience)
    {
        for (var index = 0; index < count; index++)
        {
            (await arrived.WaitAsync(patience)).Should().BeTrue("the live view was not told");
        }
    }

    public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) =>
        Tell(workflowId, executionId, $"started {nodeId}");

    public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default) =>
        Tell(workflowId, executionId, $"completed {nodeId}");

    public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default) =>
        Tell(workflowId, executionId, $"failed {nodeId}");

    private Task Tell(Guid workflowId, Guid executionId, string said)
    {
        told.Enqueue((workflowId, executionId, said));
        arrived.Release();
        return Fault is { } fault ? Task.FromException(fault) : Task.CompletedTask;
    }
}

internal sealed class AuditBook : IWorkflowAuditSink
{
    private readonly ConcurrentQueue<WorkflowAuditEvent> events = new();

    public IReadOnlyList<WorkflowAuditEvent> Events => [.. events];

    public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        events.Enqueue(auditEvent);
        return Task.CompletedTask;
    }
}

internal sealed class HeldKernels : IWorkflowRunKernels
{
    private readonly Channel<HeldKernel> opened = Channel.CreateUnbounded<HeldKernel>();
    private int count;

    public bool HostEligible => true;

    public TimeProvider Clock => TimeProvider.System;

    public IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval)
    {
        var kernel = new HeldKernel(Interlocked.Increment(ref count) == 1);
        opened.Writer.TryWrite(kernel);
        return kernel;
    }

    public Task<HeldKernel> NextAsync() => opened.Reader.ReadAsync().AsTask().WaitAsync(WorkflowRunWorld.Generous);
}

internal sealed class HeldKernel(bool holdsStep) : IWorkflowRunKernel
{
    private readonly TaskCompletionSource stepping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<MachineRunStep> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<MachineRunDelivery> delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid? WorkflowId => null;

    public StoredRun? Latest => null;

    public Task Stepping => stepping.Task.WaitAsync(WorkflowRunWorld.Generous);

    public Task Cancelled => cancelled.Task.WaitAsync(WorkflowRunWorld.Generous);

    public Task<MachineRunDelivery> Delivered => delivered.Task.WaitAsync(WorkflowRunWorld.Generous);

    public void Release(MachineRunStep step) => released.TrySetResult(step);

    public Task<MachineRunActivation> ActivateAsync(MachineRunSnapshot? granted, CancellationToken cancellationToken) =>
        Task.FromResult<MachineRunActivation>(holdsStep ? new MachineRunActivation.Step(false) : new MachineRunActivation.Idle(false));

    public Task<MachineRunStep> StepAsync(CancellationToken hostStop)
    {
        if (hostStop.IsCancellationRequested)
        {
            return Task.FromResult<MachineRunStep>(new MachineRunStep.Stopped([], false, false));
        }

        stepping.TrySetResult();
        return released.Task;
    }

    public MachineRunSignal Wake() => MachineRunSignal.Noted;

    public MachineRunSignal Deliver(MachineRunDelivery delivery)
    {
        if (holdsStep)
        {
            return MachineRunSignal.Dropped;
        }

        delivered.TrySetResult(delivery);
        return MachineRunSignal.Noted;
    }

    public MachineRunSignal Cancel()
    {
        if (holdsStep)
        {
            return MachineRunSignal.Dropped;
        }

        cancelled.TrySetResult();
        return MachineRunSignal.Noted;
    }

    public MachineRunSignal BeginDebug(IReadOnlyList<string> breakpointNodeIds, WorkflowRunDebugger debugger) =>
        MachineRunSignal.Dropped;

    public MachineRunSignal SetBreakpoints(IReadOnlyList<string> breakpointNodeIds) => MachineRunSignal.Dropped;

    public (MachineDebugCommandResult Result, MachineRunSignal Signal) Command(MachineDebugCommand command) =>
        throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed record LoggedEntry(string Category, LogLevel Level, EventId Event, string Message);

internal sealed class RecordedLogs : ILoggerFactory
{
    private readonly ConcurrentQueue<LoggedEntry> entries = new();

    public IReadOnlyList<LoggedEntry> Entries => [.. entries];

    public ILogger CreateLogger(string categoryName) => new Category(categoryName, entries);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Category(string name, ConcurrentQueue<LoggedEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LoggedEntry(name, logLevel, eventId, formatter(state, exception)));
    }
}
