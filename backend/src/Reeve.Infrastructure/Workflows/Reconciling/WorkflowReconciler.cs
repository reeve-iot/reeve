using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workflows.Reconciling;

public sealed class WorkflowReconciler(ReconcileDbContextFactory contexts, IServiceProvider services) : IReconciler
{
    public const string Type = "workflow";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var workflows = contexts.CreateWorkflow(context);
        var rows = await WorkflowStateLoader.LoadAsync(workflows, cancellationToken);
        return ResultOf(WorkflowState.Build(rows), context.Previous as WorkflowState);
    }

    internal ReconcileResult ResultOf(WorkflowState state, WorkflowState? previous)
    {
        var gone = state.GoneSince(previous);
        return new ReconcileResult(state)
        {
            Deferred = (_, _) => services.GetRequiredService<WorkflowDeletionConvergence>().RunAsync(gone),
        };
    }
}
