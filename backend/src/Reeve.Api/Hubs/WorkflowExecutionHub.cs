using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Permissions;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api.Hubs;

[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowExecutionHub : Hub
{
    private readonly WorkflowDbContext _db;

    public WorkflowExecutionHub(WorkflowDbContext db)
    {
        _db = db;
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

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(wfId));
    }

    public Task LeaveWorkflow(string workflowId) =>
        Guid.TryParse(workflowId, out var wfId)
            ? Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(wfId))
            : Task.CompletedTask;

    public static string GroupName(Guid workflowId) => $"workflow:{workflowId}";
}
