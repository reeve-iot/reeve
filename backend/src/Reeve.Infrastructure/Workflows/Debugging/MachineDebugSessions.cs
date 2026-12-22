#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using IWorkflowDebugSessions = Reeve.Application.Workflows.IWorkflowDebugSessions;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal sealed class MachineDebugSessions(
    IBackendCluster cluster,
    IWorkflowStarts starts,
    IServiceScopeFactory scopes) : IWorkflowDebugSessions
{
    public async Task<WorkflowDebugSessionView> CreateAsync(
        Guid workflowId, Guid ownerUserId, IReadOnlyList<string> breakpointNodeIds, CancellationToken cancellationToken)
    {
        await RequireOwnedAsync(workflowId, ownerUserId, cancellationToken);
        var session = Session(Guid.NewGuid());
        await session.Create(workflowId, ownerUserId, [.. breakpointNodeIds]);
        return View((await session.Get())!);
    }

    public async Task<WorkflowDebugSessionView?> FindAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await Session(sessionId).Get() is { } record ? View(record) : null;

    public Task<Guid?> OwnerAsync(Guid sessionId, CancellationToken cancellationToken) => Session(sessionId).Owner();

    public async Task<IReadOnlyList<WorkflowDebugSnapshotView>> SnapshotsAsync(Guid sessionId, CancellationToken cancellationToken) =>
        [.. (await Session(sessionId).Snapshots()).Select(WorkflowDebugRecorder.View)];

    public async Task<WorkflowDebugStart> StartAsync(
        WorkflowDebugSessionView session, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var grain = Session(session.Id);
        switch (await grain.Begin())
        {
            case WorkflowDebugBegin.Began:
                return await StartRunAsync(grain, session, inputs, cancellationToken);
            case WorkflowDebugBegin.Refused refused:
                return new WorkflowDebugStart.AlreadyStarted(refused.Status);
            case WorkflowDebugBegin.Unknown:
                return new WorkflowDebugStart.Refused(WorkflowAdmissionOutcomes.Dropped, "debug_session_deleted");
            case var begin:
                throw new InvalidOperationException($"Unknown debug session begin {begin}.");
        }
    }

    public async Task<WorkflowDebugSessionAnswer> CommandAsync(
        Guid sessionId, WorkflowDebugSessionCommand command, Guid? actorUserId, CancellationToken cancellationToken) =>
        Answer(await Session(sessionId).Command(
            command switch
            {
                WorkflowDebugSessionCommand.Step => WorkflowDebugOrder.Step,
                WorkflowDebugSessionCommand.Resume => WorkflowDebugOrder.Resume,
                WorkflowDebugSessionCommand.Kill => WorkflowDebugOrder.Kill,
                _ => throw new InvalidOperationException($"Unknown debugger command {command}."),
            },
            actorUserId));

    public async Task<WorkflowDebugSessionAnswer> DeleteAsync(Guid sessionId, CancellationToken cancellationToken) =>
        Answer(await Session(sessionId).Delete());

    public async Task SetBreakpointsAsync(Guid sessionId, IReadOnlyList<string> nodeIds, CancellationToken cancellationToken)
    {
        if (!await Session(sessionId).SetBreakpoints([.. nodeIds]))
        {
            throw new InvalidOperationException($"Debug session {sessionId} not found.");
        }
    }

    private IWorkflowDebugSessionGrain Session(Guid sessionId) =>
        cluster.Grains.GetGrain<IWorkflowDebugSessionGrain>(sessionId);

    private async Task RequireOwnedAsync(Guid workflowId, Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var owned = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows
            .AnyAsync(workflow => workflow.Id == workflowId && workflow.CreatedByUserId == ownerUserId, cancellationToken);
        if (!owned)
        {
            throw new WorkflowNotFoundException(workflowId);
        }
    }

    private async Task<WorkflowDebugStart> StartRunAsync(
        IWorkflowDebugSessionGrain grain, WorkflowDebugSessionView session, IReadOnlyDictionary<string, object?>? inputs,
        CancellationToken cancellationToken)
    {
        var command = new WorkflowStartCommand(session.WorkflowId)
        {
            Arguments = inputs ?? new Dictionary<string, object?>(),
            RecordLogEntries = true,
            DebugSessionId = session.Id,
        };
        WorkflowStartResult result;
        try
        {
            result = await starts.StartAsync(command, cancellationToken);
        }
        catch (WorkflowStartUnansweredException unanswered) when (unanswered.Kind == WorkflowStartUnansweredKind.Undecided)
        {
            await ConfirmAsync(grain, session);
            throw;
        }
        catch
        {
            await grain.NotStarted();
            throw;
        }

        switch (result)
        {
            case WorkflowStartResult.Started or WorkflowStartResult.Queued or WorkflowStartResult.RestartPending:
                await ConfirmAsync(grain, session);
                return new WorkflowDebugStart.Started();
            case WorkflowStartResult.Cancelled:
                await grain.NotStarted();
                return new WorkflowDebugStart.Refused("cancelled", "cancelled_while_waiting");
            case WorkflowStartResult.NotStarted refused:
                await grain.NotStarted();
                return new WorkflowDebugStart.Refused(refused.Outcome, refused.Reason);
            default:
                throw new InvalidOperationException($"Unknown workflow start result {result}.");
        }
    }

    private async Task ConfirmAsync(IWorkflowDebugSessionGrain grain, WorkflowDebugSessionView session)
    {
        if (await grain.Placed())
        {
            await cluster.Grains.GetGrain<IWorkflowGrain>(session.WorkflowId).Cancel(session.Id);
        }
    }

    private static WorkflowDebugSessionView View(WorkflowDebugSessionRecord record) => new(
        record.Id, record.WorkflowId, record.ExecutionId, record.OwnerUserId, record.BreakpointsJson,
        record.PauseNodeId, record.Status, record.CreatedAt, record.LastActivity);

    private static WorkflowDebugSessionAnswer Answer(WorkflowDebugReply reply) => new(
        reply.Kind switch
        {
            WorkflowDebugReplyKind.Applied => WorkflowDebugAnswerOutcome.Applied,
            WorkflowDebugReplyKind.NotFound => WorkflowDebugAnswerOutcome.NotFound,
            WorkflowDebugReplyKind.WrongState => WorkflowDebugAnswerOutcome.WrongState,
            WorkflowDebugReplyKind.NotHeld => WorkflowDebugAnswerOutcome.NotHeld,
            WorkflowDebugReplyKind.Unconfirmed => WorkflowDebugAnswerOutcome.Unconfirmed,
            _ => throw new InvalidOperationException($"Unknown debugger reply {reply.Kind}."),
        },
        reply.Status);
}
