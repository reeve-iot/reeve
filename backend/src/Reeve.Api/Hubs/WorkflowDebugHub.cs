using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Hubs;

public sealed record WorkflowDebugCommandAnswer(string Outcome, string? Status)
{
    public static WorkflowDebugCommandAnswer From(WorkflowDebugSessionAnswer answer) =>
        new(answer.Outcome.ToString(), answer.Status);
}

[Authorize(Policy = PermissionCodes.AutomationsManage)]
[RefusesDeviceFilteredToken]
public sealed class WorkflowDebugHub(IWorkflowDebugSessions debugSessions) : Hub
{
    public const string Route = "/hubs/workflow-debug";

    public async Task JoinDebugSession(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(sessionId));
    }

    public async Task LeaveDebugSession(string sessionId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(sessionId));
    }

    public Task<WorkflowDebugCommandAnswer> Step(string sessionId) => CommandAsync(sessionId, WorkflowDebugSessionCommand.Step);

    public Task<WorkflowDebugCommandAnswer> StepInto(string sessionId) => CommandAsync(sessionId, WorkflowDebugSessionCommand.Step);

    public Task<WorkflowDebugCommandAnswer> StepOver(string sessionId) => CommandAsync(sessionId, WorkflowDebugSessionCommand.Step);

    public Task<WorkflowDebugCommandAnswer> Resume(string sessionId) => CommandAsync(sessionId, WorkflowDebugSessionCommand.Resume);

    public Task<WorkflowDebugCommandAnswer> Kill(string sessionId) => CommandAsync(sessionId, WorkflowDebugSessionCommand.Kill);

    public async Task SetBreakpoints(string sessionId, List<string> nodeIds)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        await AnswerStartingAsync(async () =>
        {
            await debugSessions.SetBreakpointsAsync(ParseSessionId(sessionId), nodeIds, CancellationToken.None);
            return true;
        });
    }

    internal static string GroupName(string sessionId) => $"debug-session:{sessionId}";

    private async Task<WorkflowDebugCommandAnswer> CommandAsync(string sessionId, WorkflowDebugSessionCommand command)
    {
        if (!await CallerFindsSessionAsync(sessionId))
            return WorkflowDebugCommandAnswer.From(new WorkflowDebugSessionAnswer(WorkflowDebugAnswerOutcome.NotFound));

        return WorkflowDebugCommandAnswer.From(await AnswerStartingAsync(() => debugSessions.CommandAsync(
            ParseSessionId(sessionId), command, TryGetCallerUserId(), CancellationToken.None)));
    }

    private static async Task<T> AnswerStartingAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (WorkflowHostStartingException starting)
        {
            throw new HubException(starting.Message);
        }
    }

    private static Guid ParseSessionId(string sessionId)
    {
        if (!Guid.TryParse(sessionId, out var id))
            throw new HubException("Invalid sessionId.");
        return id;
    }

    private Guid? TryGetCallerUserId()
    {
        if (Context.UserIdentifier is null) return null;
        return Guid.TryParse(Context.UserIdentifier, out var id) ? id : null;
    }

    private async Task AuthorizeSessionAccessAsync(string sessionId)
    {
        if (!await CallerFindsSessionAsync(sessionId))
            throw NotTheOwner();
    }

    private async Task<bool> CallerFindsSessionAsync(string sessionId)
    {
        if (Context.UserIdentifier is null)
            throw new HubException("Unauthorized.");

        if (!Guid.TryParse(Context.UserIdentifier, out var callerId))
            throw new HubException("Unauthorized.");

        if (!Guid.TryParse(sessionId, out var id))
            throw new HubException("Invalid sessionId.");

        if (Context.User?.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.HomeManage) == true)
            return true;

        var owner = await AnswerStartingAsync(() => debugSessions.OwnerAsync(id, CancellationToken.None));
        if (owner is not null && owner != callerId)
            throw NotTheOwner();
        return owner is not null;
    }

    private static HubException NotTheOwner() =>
        new("Access denied: you are not the owner of this debug session.");
}
