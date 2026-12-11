using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Blueprints;

internal sealed record BlueprintImported(
    WorkflowResponse Workflow,
    IReadOnlyList<DroppedWorkflowSecretResponse> DroppedSecrets,
    BlueprintInstallation Installation);

internal sealed class BlueprintInstallationImport(
    ReeveDbContext db,
    WorkflowService workflowService,
    ISystemClock clock,
    IChangeLog changeLog)
{
    public async Task<BlueprintImported> ImportAsync(
        Guid userId, WorkflowImportRequest importRequest, Guid repoId, string blueprintId, string version, string inputBindingsJson,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var handover = ConfigWrite.Adopt(transaction);
        try
        {
            var imported = await workflowService.ImportWorkflowAsync(userId, importRequest, cancellationToken);
            var workflow = imported.Workflow;

            var installation = new BlueprintInstallation(
                Guid.NewGuid(), workflow.Id, repoId, blueprintId,
                version, null,
                clock.UtcNow, userId,
                inputBindingsJson: inputBindingsJson,
                status: BlueprintInstallationStatus.Active);

            db.BlueprintInstallations.Add(installation);
            await db.SaveChangesAsync(cancellationToken);

            await handover.AppendAsync(changeLog, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new BlueprintImported(workflow, imported.DroppedSecrets, installation);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
