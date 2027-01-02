using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Automations;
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
    ISystemClock clock) : IAutomationFolderService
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

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await UserRows.LockForReferenceAsync(db, userId, cancellationToken).ConfigureAwait(false))
            throw new UserNotFoundException(userId);

        db.AutomationFolders.Add(folder);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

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

        if (await HoldsAnythingAsync(folderId, cancellationToken).ConfigureAwait(false))
            await DeviceModelLock.TakeAsync(db, cancellationToken).ConfigureAwait(false);
        if (!await AutomationFolderLock.TakeForDeleteAsync(db, userId, folderId, cancellationToken).ConfigureAwait(false))
            throw new AutomationFolderNotFoundException(folderId);
        var folder = await db.AutomationFolders
            .FirstAsync(f => f.Id == folderId && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);

        var automations = await db.Automations.Where(a => a.FolderId == folderId).ToListAsync(cancellationToken).ConfigureAwait(false);

        await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            var now = clock.UtcNow;
            var folderKey = folderId.ToString("D");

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

        await using var write = await AutomationRowWrite.BeginAsync(db, automations.Select(a => a.Id).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var automation in automations.Where(a => a.FolderId == folderId))
        {
            automation.Update(automation.Name, automation.Description, automation.WorkflowId, automation.InputParametersJson, clock.UtcNow, null);
        }

        db.AutomationFolders.Remove(folder);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (ownTransaction is not null)
            await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HoldsAnythingAsync(Guid folderId, CancellationToken cancellationToken)
    {
        var folderKey = folderId.ToString("D");
        return await db.Automations.AnyAsync(a => a.FolderId == folderId, cancellationToken).ConfigureAwait(false)
            || await workflowDb.Workflows
                .AnyAsync(workflow => PostgresJsonFunctions.JsonbObjectFieldText(workflow.HostMetadata!, "folderId") == folderKey, cancellationToken)
                .ConfigureAwait(false);
    }

    private static AutomationFolderResponse MapToResponse(AutomationFolder f) => new(
        f.Id, f.Name, f.Icon, f.Color, f.CreatedByUserId, f.CreatedAtUtc, f.UpdatedAtUtc);
}
