using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class RemovedUserFolders(
    WorkflowDbContext workflowDb,
    ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction,
    ISystemClock clock) : IFollow<UserRemoved>
{
    public async Task HandleAsync(UserRemoved happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        var folderIds = await db.AutomationFolders
            .Where(folder => folder.CreatedByUserId == happened.UserId)
            .Select(folder => folder.Id)
            .ToListAsync(ct);
        if (folderIds.Count == 0) return;
        await DeviceModelLock.TakeAsync(db, ct);
        var folders = new AutomationFolderService(db, workflowDb, workflowTransaction, clock);
        foreach (var folderId in folderIds)
        {
            await folders.DeleteFolderAsync(happened.UserId, folderId, ct);
        }
    }
}
