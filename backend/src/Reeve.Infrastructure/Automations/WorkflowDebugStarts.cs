using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

public interface IWorkflowDebugStarts
{
    Task<WorkflowAdmissionDecision> StartAsync(
        Guid sessionId, Guid workflowId, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken);
}

internal sealed class WorkflowDebugStarts(
    IWorkflowEngine engine,
    IServiceScopeFactory scopeFactory,
    IWorkflowDebugNotifier notifier,
    ISystemClock clock,
    ILogger<WorkflowDebugStarts> logger) : IWorkflowDebugStarts
{
    private readonly WorkflowStartRefusalLog _starts = new();

    public async Task<WorkflowAdmissionDecision> StartAsync(
        Guid sessionId, Guid workflowId, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken)
    {
        var decided = new TaskCompletionSource<WorkflowAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new WorkflowStart(workflowId)
        {
            Inputs = inputs,
            Observation = new WorkflowRunObservation
            {
                RecordLogEntries = true,
                DebugSessionId = sessionId,
                OnAdmissionDecided = decision => decided.TrySetResult(decision),
            },
        };
        var background = Task.Run(async () =>
        {
            try
            {
                await _starts.StartAsync(engine, logger, start, CancellationToken.None);
            }
            catch (Exception ex)
            {
                decided.TrySetResult(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Failed)
                {
                    Exception = ex,
                });
            }
            finally
            {
                await EndUnboundSessionAsync(sessionId);
            }
        }, CancellationToken.None);

        var decision = await decided.Task.WaitAsync(cancellationToken);
        if (decision.Kind is WorkflowAdmissionDecisionKind.Failed or WorkflowAdmissionDecisionKind.Refused)
            await background.WaitAsync(cancellationToken);
        return decision;
    }

    private async Task EndUnboundSessionAsync(Guid sessionId)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            var session = await db.WorkflowDebugSessions.FirstOrDefaultAsync(s => s.Id == sessionId, CancellationToken.None);
            if (session is not { Status: WorkflowDebugSessionStatus.Idle })
                return;

            session.Transition(WorkflowDebugSessionStatus.Cancelled, clock.UtcNow);
            await db.SaveChangesAsync(CancellationToken.None);
            await notifier.NotifyCompletedAsync(sessionId, nameof(WorkflowDebugSessionStatus.Cancelled), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Debug session {SessionId}: no run bound it, and it could not be ended.", sessionId);
        }
    }
}
