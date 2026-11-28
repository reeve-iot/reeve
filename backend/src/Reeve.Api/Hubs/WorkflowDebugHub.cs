using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Debug;

namespace Reeve.Api.Hubs;

public sealed record WorkflowDebugCommandAnswer(string Outcome, string? Status)
{
    public static WorkflowDebugCommandAnswer From(WorkflowDebugCommandResult result) =>
        new(result.Outcome.ToString(), result.Status?.ToString());
}

[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowDebugHub : Hub
{
    public const string Route = "/hubs/workflow-debug";

    private readonly WorkflowDbContext _db;
    private readonly IWorkflowDebugSessionService _debugSessionService;

    public WorkflowDebugHub(WorkflowDbContext db, IWorkflowDebugSessionService debugSessionService)
    {
        _db = db;
        _debugSessionService = debugSessionService;
    }

    public async Task JoinDebugSession(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(sessionId));
    }

    public async Task LeaveDebugSession(string sessionId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(sessionId));
    }

    public async Task<WorkflowDebugCommandAnswer> Step(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        return WorkflowDebugCommandAnswer.From(await _debugSessionService.StepAsync(ParseSessionId(sessionId)));
    }

    public async Task<WorkflowDebugCommandAnswer> StepInto(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        return WorkflowDebugCommandAnswer.From(await _debugSessionService.StepIntoAsync(ParseSessionId(sessionId)));
    }

    public async Task<WorkflowDebugCommandAnswer> StepOver(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        return WorkflowDebugCommandAnswer.From(await _debugSessionService.StepOverAsync(ParseSessionId(sessionId)));
    }

    public async Task<WorkflowDebugCommandAnswer> Resume(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        return WorkflowDebugCommandAnswer.From(await _debugSessionService.ResumeAsync(ParseSessionId(sessionId), TryGetCallerUserId()));
    }

    public async Task<WorkflowDebugCommandAnswer> Kill(string sessionId)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        return WorkflowDebugCommandAnswer.From(await _debugSessionService.KillAsync(
            ParseSessionId(sessionId),
            TryGetCallerUserId(),
            reason: "user_initiated_kill"));
    }

    public async Task SetBreakpoints(string sessionId, List<string> nodeIds)
    {
        await AuthorizeSessionAccessAsync(sessionId);
        await _debugSessionService.SetBreakpointsAsync(ParseSessionId(sessionId), nodeIds);
    }

    internal static string GroupName(string sessionId) => $"debug-session:{sessionId}";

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
        if (Context.UserIdentifier is null)
            throw new HubException("Unauthorized.");

        if (!Guid.TryParse(Context.UserIdentifier, out var callerId))
            throw new HubException("Unauthorized.");

        if (!Guid.TryParse(sessionId, out var id))
            throw new HubException("Invalid sessionId.");

        if (Context.User?.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.HomeManage) == true)
            return;

        var isOwner = await _db.WorkflowDebugSessions
            .AnyAsync(s => s.Id == id && s.OwnerUserId == callerId);

        if (!isOwner)
            throw new HubException("Access denied: you are not the owner of this debug session.");
    }
}
