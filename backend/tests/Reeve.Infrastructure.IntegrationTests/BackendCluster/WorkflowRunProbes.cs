#pragma warning disable RWMACHINE001
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using WorkflowFire = Reeve.Infrastructure.Workflows.Grains.WorkflowFire;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class PlaceRecorder
{
    private readonly ConcurrentQueue<Guid> released = new();

    public IReadOnlyCollection<Guid> Released => released;

    public void Record(Guid workflowId) => released.Enqueue(workflowId);
}

internal sealed class RecordingWorkflowGrain(PlaceRecorder places) : Grain, IWorkflowGrain
{
    public Task PlaceReleased()
    {
        places.Record(this.GetPrimaryKey());
        return Task.CompletedTask;
    }

    public Task<WorkflowStartOpening> Open(WorkflowFire? fire) => throw new NotSupportedException();

    public Task<WorkflowStartAnswer> Admit(Guid executionId) => throw new NotSupportedException();

    public Task Reconcile() => throw new NotSupportedException();

    public Task<WorkflowCancelAnswer> Cancel(Guid executionId) => throw new NotSupportedException();
}

internal sealed class LeafHold(bool honorsCancellation)
{
    private readonly TaskCompletionSource<string> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> Entered => entered.Task;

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

    public void Resume(JsonElement outcome) => resumed.Enqueue(outcome.GetRawText());

    public int CountOf(string node) => executions.Count(execution => execution.Node == node);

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

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return new Dictionary<string, object?>();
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

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await board.ExecuteAsync(silo, context.NodeId!, cancellationToken);
        return new Dictionary<string, object?>();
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
}
