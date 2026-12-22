#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowBootSweep(
    IMachineRunStore store,
    IGrainFactory grains,
    ILogger<WorkflowBootSweep> logger) : ILifecycleParticipant<ISiloLifecycle>, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private Task sweeping = Task.CompletedTask;

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(
            nameof(WorkflowBootSweep),
            ServiceLifecycleStage.Active + 1,
            _ =>
            {
                sweeping = Task.Run(() => SweepAsync(stopping.Token), CancellationToken.None);
                return Task.CompletedTask;
            },
            async _ =>
            {
                await stopping.CancelAsync();
                await sweeping;
            });

    public void Dispose() => stopping.Dispose();

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await store.ListUnfinishedAsync(null, cancellationToken);
            foreach (var workflowId in rows.Select(row => row.WorkflowId).Distinct())
            {
                await ReconcileAsync(workflowId, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogRunsNotListed(logger, exception);
        }
    }

    private async Task ReconcileAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        try
        {
            await grains.GetGrain<IWorkflowGrain>(workflowId).Reconcile().WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogWorkflowNotReconciled(logger, exception, workflowId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The unfinished workflow runs could not be listed at start; each workflow is reconciled at its next tick or start.")]
    private static partial void LogRunsNotListed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} could not be reconciled at start.")]
    private static partial void LogWorkflowNotReconciled(ILogger logger, Exception exception, Guid workflowId);
}
