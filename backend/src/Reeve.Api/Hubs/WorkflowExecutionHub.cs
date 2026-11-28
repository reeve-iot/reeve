using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Permissions;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Api.Services;

namespace Reeve.Api.Hubs;

[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowExecutionHub : Hub
{
    private readonly WorkflowDbContext _db;
    private readonly IWorkflowWatcherRegistry _watchers;

    public WorkflowExecutionHub(WorkflowDbContext db, IWorkflowWatcherRegistry watchers)
    {
        _db = db;
        _watchers = watchers;
    }

    public const string Route = "/hubs/workflows";

    public async Task JoinWorkflow(string workflowId)
    {
        if (Context.UserIdentifier == null)
            throw new HubException("Unauthorized");

        var userId = Guid.Parse(Context.UserIdentifier);
        if (!Guid.TryParse(workflowId, out var wfId))
            throw new HubException("Invalid workflowId");

        var exists = await _db.Workflows.AnyAsync(w => w.Id == wfId && w.CreatedByUserId == userId);
        if (!exists)
            throw new HubException("Workflow not found or access denied.");

        await _watchers.AddAsync(wfId, Context.ConnectionId);
        try
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(wfId));
            if (Context.ConnectionAborted.IsCancellationRequested)
            {
                await _watchers.RemoveAsync(wfId, Context.ConnectionId);
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(wfId));
            }
        }
        catch
        {
            await _watchers.RemoveAsync(wfId, Context.ConnectionId);
            throw;
        }
    }

    public async Task LeaveWorkflow(string workflowId)
    {
        if (Guid.TryParse(workflowId, out var wfId))
        {
            await _watchers.RemoveAsync(wfId, Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(wfId));
            return;
        }
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"workflow:{workflowId}");
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await _watchers.RemoveConnectionAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public static string GroupName(Guid workflowId) => $"workflow:{workflowId}";
}
