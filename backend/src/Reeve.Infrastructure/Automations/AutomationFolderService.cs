using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Automations;

public sealed class AutomationFolderService(
    ReeveDbContext db,
    ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb,
    ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction,
    ISystemClock clock,
    IChangeLog changeLog) : IAutomationFolderService
{
    public async Task<IReadOnlyCollection<AutomationFolderResponse>> GetFoldersAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var folders = await db.AutomationFolders
            .AsNoTracking()
            .Where(f => f.CreatedByUserId == userId)
            .OrderBy(f => f.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return folders.Select(MapToResponse).ToArray();
    }

    public async Task<AutomationFolderResponse> GetFolderAsync(Guid userId, Guid folderId, CancellationToken cancellationToken = default)
    {
        var folder = await db.AutomationFolders
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == folderId && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationFolderNotFoundException(folderId);

        return MapToResponse(folder);
    }

    public async Task<AutomationFolderResponse> CreateFolderAsync(Guid userId, CreateAutomationFolderRequest request, CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var folder = new AutomationFolder(
            Guid.NewGuid(), request.Name, request.Icon, request.Color, userId, now);

        db.AutomationFolders.Add(folder);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return MapToResponse(folder);
    }

    public async Task<AutomationFolderResponse> UpdateFolderAsync(Guid userId, Guid folderId, UpdateAutomationFolderRequest request, CancellationToken cancellationToken = default)
    {
        var folder = await db.AutomationFolders
            .FirstOrDefaultAsync(f => f.Id == folderId && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationFolderNotFoundException(folderId);

        folder.Update(request.Name, request.Icon, request.Color, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return MapToResponse(folder);
    }

    public async Task DeleteFolderAsync(Guid userId, Guid folderId, CancellationToken cancellationToken = default)
    {
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;
        await using var transactionScope = ownTransaction;
        var handover = ownTransaction is null ? null : ConfigWrite.Adopt(ownTransaction);

        if (!await AutomationFolderLock.TakeForDeleteAsync(db, userId, folderId, cancellationToken).ConfigureAwait(false))
            throw new AutomationFolderNotFoundException(folderId);
        var folder = await db.AutomationFolders
            .FirstAsync(f => f.Id == folderId && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);

        var automations = await db.Automations.Where(a => a.FolderId == folderId).ToListAsync(cancellationToken).ConfigureAwait(false);

        await using var write = await AutomationRowWrite.BeginAsync(db, automations.Select(a => a.Id).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var automation in automations.Where(a => a.FolderId == folderId))
        {
            automation.Update(automation.Name, automation.Description, automation.WorkflowId, automation.InputParametersJson, clock.UtcNow, null);
            AutomationModelBlock.ClearResumeMarker(db, automation);
        }

        db.AutomationFolders.Remove(folder);

        await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            var now = clock.UtcNow;
            var folderKey = folderId.ToString("D");

            // Host_metadata is not a captured workflow column; only the current version id is
            await workflowDb.Workflows
                .Where(workflow => PostgresJsonFunctions.JsonbObjectFieldText(workflow.HostMetadata!, "folderId") == folderKey)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(workflow => workflow.HostMetadata, workflow =>
                        PostgresJsonFunctions.NullIfEmptyObject(PostgresJsonFunctions.JsonbDelete(workflow.HostMetadata!, "folderId")))
                    .SetProperty(workflow => workflow.UpdatedAtUtc, now)
                    .SetProperty(workflow => workflow.Revision, workflow => workflow.Revision + 1), cancellationToken)
                .ConfigureAwait(false);
            await workflowScope.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (ownTransaction is not null)
        {
            await handover!.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static AutomationFolderResponse MapToResponse(AutomationFolder f) => new(
        f.Id, f.Name, f.Icon, f.Color, f.CreatedByUserId, f.CreatedAtUtc, f.UpdatedAtUtc);
}
