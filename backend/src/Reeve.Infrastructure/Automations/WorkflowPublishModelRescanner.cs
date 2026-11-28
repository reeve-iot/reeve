using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowPublishModelRescanner
{
    public static async Task RescanAsync(
        ReeveDbContext db,
        IDeviceModelRevalidator modelRevalidator,
        Guid workflowId,
        IReadOnlyCollection<Guid> devicesBeforeWrite,
        CancellationToken cancellationToken)
    {
        try
        {
            await modelRevalidator.RevalidateObjectAsync("workflow", workflowId, devicesBeforeWrite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RescanDependentsAsync(db, modelRevalidator, workflowId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public static async Task RescanDependentsAsync(
        ReeveDbContext db,
        IDeviceModelRevalidator modelRevalidator,
        Guid workflowId,
        CancellationToken cancellationToken)
    {
        var automationIds = await db.Automations.AsNoTracking()
            .Where(automation => automation.WorkflowId == workflowId)
            .Select(automation => automation.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var automationId in automationIds)
            await modelRevalidator.RevalidateObjectAsync("automation", automationId, [], cancellationToken).ConfigureAwait(false);
        await modelRevalidator.RevalidateCallersOfWorkflowAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
        await modelRevalidator.ReapplyBlockingAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
    }
}
