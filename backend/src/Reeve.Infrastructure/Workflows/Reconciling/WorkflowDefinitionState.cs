using System.Collections.Frozen;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Reconciling;

public sealed class WorkflowDefinitionState
{
    private readonly FrozenDictionary<Guid, WorkflowRow> workflows;
    private readonly FrozenDictionary<Guid, bool> enabled;

    private WorkflowDefinitionState(FrozenDictionary<Guid, WorkflowRow> workflows, FrozenDictionary<Guid, bool> enabled)
    {
        this.workflows = workflows;
        this.enabled = enabled;
    }

    internal static WorkflowDefinitionState Build(
        IReadOnlyList<WorkflowRow> workflows, IReadOnlyList<WorkflowEnabledRow> enabled) =>
        new(
            workflows.ToFrozenDictionary(row => row.Id),
            enabled.ToFrozenDictionary(row => row.WorkflowId, row => row.IsEnabled));

    internal WorkflowRow? Find(Guid workflowId) => workflows.GetValueOrDefault(workflowId);

    internal bool IsEnabled(Guid workflowId) => WorkflowEnabledPolicy.Resolve(enabled, workflowId);
}

internal sealed record WorkflowRow(
    Guid Id,
    string Name,
    Guid CreatedByUserId,
    Guid? CurrentVersionId,
    string? ImportWarningsJson,
    int? ExecutionTimeoutSeconds,
    string? RetryPolicyJson,
    WorkflowMode Mode,
    int MaxConcurrentRuns,
    int MaxQueuedRuns,
    WorkflowOverflowBehavior OverflowBehavior);

internal sealed record WorkflowEnabledRow(Guid WorkflowId, bool IsEnabled);
