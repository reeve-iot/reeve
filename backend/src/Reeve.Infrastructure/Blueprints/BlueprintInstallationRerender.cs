using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Blueprints;

internal sealed record BlueprintRerender(
    Guid UserId,
    BlueprintInstallation Installation,
    string Version,
    WorkflowExportDto ResolvedExport,
    bool DiscardDraft,
    string ContentJson,
    Dictionary<string, object?> Bindings);

internal sealed record BlueprintPublishedVersion(Guid Id, int VersionNumber);

internal sealed record BlueprintRerendered(BlueprintInstall? HistoryRow, BlueprintPublishedVersion? Published);

internal sealed class BlueprintInstallationRerender(
    ReeveDbContext db,
    IWorkflowEditorTransaction workflowTransaction,
    IDeviceModelRevalidator modelRevalidator,
    BlueprintWorkflowRerender workflowRerender,
    BlueprintInstallHistoryWriter history,
    IAuditWriter auditWriter)
{
    public async Task<BlueprintRerendered> ApplyAsync(BlueprintRerender rerender, CancellationToken cancellationToken)
    {
        var installation = rerender.Installation;
        WorkflowRerenderOutcome outcome;
        BlueprintInstall? historyRow;
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            outcome = await RerenderWorkflowAsync(rerender, cancellationToken);

            var bindingsJson = JsonSerializer.Serialize(rerender.Bindings);
            historyRow = history.StageVersionMove(installation, installation.InstalledVersion, rerender.Version);
            installation.UpdateBindings(bindingsJson, rerender.Version);
            await db.SaveChangesAsync(cancellationToken);
            await history.WriteSnapshotAsync(historyRow, rerender.ContentJson, bindingsJson, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }

        if (outcome.Rerendered is { } rerendered)
        {
            await WorkflowPublishModelRescanner.RescanAsync(db, modelRevalidator, installation.WorkflowId, outcome.DevicesBefore, CancellationToken.None);
            await WorkflowSecretBindingAudit.WriteAsync(
                auditWriter, rerender.UserId, installation.WorkflowId, rerendered.BoundReferences, rerendered.DroppedReferences, CancellationToken.None);
        }

        return new BlueprintRerendered(historyRow, outcome.Published);
    }

    private sealed record WorkflowRerenderOutcome(
        IReadOnlyCollection<Guid> DevicesBefore, WorkflowSecretAdmission? Rerendered, BlueprintPublishedVersion? Published);

    private async Task<WorkflowRerenderOutcome> RerenderWorkflowAsync(BlueprintRerender rerender, CancellationToken cancellationToken)
    {
        var installation = rerender.Installation;
        IReadOnlyCollection<Guid> devicesBefore = [];
        WorkflowSecretAdmission? rerendered = null;
        BlueprintPublishedVersion? published = null;
        await using var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false);
        var workflow = await workflowRerender.BumpAndLoadAsync(installation.WorkflowId, cancellationToken);

        if (workflow != null)
        {
            if (installation.WorkflowSwitchedOffByBindingError)
                await BlueprintWorkflowSwitch.SetEnabledAsync(db, workflow.Id, true, cancellationToken);

            if (!BlueprintWorkflowRerender.IsUnchanged(workflow, rerender.ResolvedExport))
            {
                devicesBefore = await modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", installation.WorkflowId, cancellationToken);
                rerendered = await workflowRerender.PersistAsync(
                    rerender.UserId, workflow, rerender.ResolvedExport, rerender.DiscardDraft, cancellationToken);
                published = new BlueprintPublishedVersion(workflow.CurrentVersion!.Id, workflow.CurrentVersion.VersionNumber);
            }
            await workflowRerender.SaveChangesAsync(cancellationToken);
        }

        await workflowScope.CommitAsync(cancellationToken);
        return new WorkflowRerenderOutcome(devicesBefore, rerendered, published);
    }
}
