using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Debug;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class EngineDebugSessions(
    IWorkflowDebugSessionService sessions,
    IWorkflowDebugStarts starts,
    IServiceScopeFactory scopes) : IWorkflowDebugSessions
{
    public async Task<WorkflowDebugSessionView> CreateAsync(
        Guid workflowId, Guid ownerUserId, IReadOnlyList<string> breakpointNodeIds, CancellationToken cancellationToken)
    {
        var session = await sessions.CreateAsync(workflowId, ownerUserId, cancellationToken);
        if (breakpointNodeIds.Count > 0)
        {
            await sessions.SetBreakpointsAsync(session.Id, breakpointNodeIds, cancellationToken);
            session = (await sessions.GetAsync(session.Id, cancellationToken))!;
        }

        return View(session);
    }

    public async Task<WorkflowDebugSessionView?> FindAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await sessions.GetAsync(sessionId, cancellationToken) is { } session ? View(session) : null;

    public async Task<Guid?> OwnerAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowDebugSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => (Guid?)session.OwnerUserId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkflowDebugSnapshotView>> SnapshotsAsync(Guid sessionId, CancellationToken cancellationToken) =>
        [.. (await sessions.GetSnapshotsAsync(sessionId, cancellationToken)).Select(View)];

    public async Task<WorkflowDebugStart> StartAsync(
        WorkflowDebugSessionView session, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken)
    {
        var admission = await starts.StartAsync(session.Id, session.WorkflowId, inputs, cancellationToken);
        if (admission.Kind is not (WorkflowAdmissionDecisionKind.Failed or WorkflowAdmissionDecisionKind.Refused))
        {
            return new WorkflowDebugStart.Started();
        }

        if (admission.Exception is { } refusal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(refusal).Throw();
        }

        return new WorkflowDebugStart.Refused(admission.Outcome, admission.Reason);
    }

    public async Task<WorkflowDebugSessionAnswer> CommandAsync(
        Guid sessionId, WorkflowDebugSessionCommand command, Guid? actorUserId, CancellationToken cancellationToken) =>
        Answer(command switch
        {
            WorkflowDebugSessionCommand.Step => await sessions.StepAsync(sessionId),
            WorkflowDebugSessionCommand.Resume => await sessions.ResumeAsync(sessionId, actorUserId),
            WorkflowDebugSessionCommand.Kill => await sessions.KillAsync(sessionId, actorUserId, reason: "user_initiated_kill"),
            _ => throw new InvalidOperationException($"Unknown debugger command {command}."),
        });

    public async Task<WorkflowDebugSessionAnswer> DeleteAsync(Guid sessionId, CancellationToken cancellationToken) =>
        Answer(await sessions.DeleteAsync(sessionId, force: false, cancellationToken));

    public Task SetBreakpointsAsync(Guid sessionId, IReadOnlyList<string> nodeIds, CancellationToken cancellationToken) =>
        sessions.SetBreakpointsAsync(sessionId, nodeIds, cancellationToken);

    private static WorkflowDebugSessionView View(WorkflowDebugSessionResponse session) => new(
        session.Id, session.WorkflowId, session.WorkflowExecutionLogId, session.OwnerUserId, session.BreakpointsJson,
        session.CurrentPauseNodeId, session.Status, session.CreatedAtUtc, session.LastActivityUtc);

    private static WorkflowDebugSnapshotView View(WorkflowDebugSnapshotResponse snapshot) => new(
        snapshot.Id, snapshot.DebugSessionId, snapshot.NodeId, snapshot.CapturedAtUtc, snapshot.InputsJson,
        snapshot.OutputsJson, snapshot.VariablesJson, snapshot.ExpressionEvalsJson);

    private static WorkflowDebugSessionAnswer Answer(WorkflowDebugCommandResult result) => new(
        result.Outcome switch
        {
            WorkflowDebugCommandOutcome.Applied => WorkflowDebugAnswerOutcome.Applied,
            WorkflowDebugCommandOutcome.NotFound => WorkflowDebugAnswerOutcome.NotFound,
            WorkflowDebugCommandOutcome.WrongState => WorkflowDebugAnswerOutcome.WrongState,
            WorkflowDebugCommandOutcome.NotHeld => WorkflowDebugAnswerOutcome.NotHeld,
            WorkflowDebugCommandOutcome.Unconfirmed => WorkflowDebugAnswerOutcome.Unconfirmed,
            WorkflowDebugCommandOutcome.NotEnded => WorkflowDebugAnswerOutcome.NotEnded,
            _ => throw new InvalidOperationException($"Unknown debugger command outcome {result.Outcome}."),
        },
        result.Status?.ToString());
}
