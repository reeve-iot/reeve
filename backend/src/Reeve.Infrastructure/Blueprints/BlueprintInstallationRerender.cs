using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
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
    WorkflowSettlements settlements,
    BlueprintWorkflowRerender workflowRerender,
    BlueprintInstallHistoryWriter history,
    IAuditWriter auditWriter)
{
    public async Task<BlueprintRerendered> ApplyAsync(BlueprintRerender rerender, CancellationToken cancellationToken)
    {
        var installation = rerender.Installation;
        WorkflowRerenderOutcome outcome;
        var candidate = await workflowRerender.CompileChangeAsync(rerender, cancellationToken);
        var bindingsJson = JsonSerializer.Serialize(rerender.Bindings);
        var historyRow = history.StageVersionMove(installation, installation.InstalledVersion, rerender.Version);
        await history.WriteSnapshotAsync(historyRow, rerender.ContentJson, bindingsJson, cancellationToken);
        using var accompanied = candidate is null
            ? null
            : settlements.Accompany(settlements.Rewrite(installation.WorkflowId, () => candidate.ReplacedInputs));
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            outcome = await RerenderWorkflowAsync(rerender, candidate, cancellationToken);

            installation.UpdateBindings(bindingsJson, rerender.Version);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }

        if (outcome.Rerendered is { } rerendered)
        {
            await WorkflowSecretBindingAudit.WriteAsync(
                auditWriter, rerender.UserId, installation.WorkflowId, rerendered.BoundReferences, rerendered.DroppedReferences, CancellationToken.None);
        }

        return new BlueprintRerendered(historyRow, outcome.Published);
    }

    private sealed record WorkflowRerenderOutcome(WorkflowSecretAdmission? Rerendered, BlueprintPublishedVersion? Published);

    private async Task<WorkflowRerenderOutcome> RerenderWorkflowAsync(
        BlueprintRerender rerender, BlueprintRerenderCandidate? candidate, CancellationToken cancellationToken)
    {
        var installation = rerender.Installation;
        WorkflowSecretAdmission? rerendered = null;
        BlueprintPublishedVersion? published = null;
        await using var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false);
        var workflow = await workflowRerender.BumpAndLoadAsync(installation.WorkflowId, cancellationToken);

        if (workflow != null)
        {
            candidate?.Replaces(workflow);

            if (installation.WorkflowSwitchedOffByBindingError)
                await BlueprintWorkflowSwitch.SetEnabledAsync(db, workflow.Id, true, cancellationToken);

            if (!BlueprintWorkflowRerender.IsUnchanged(workflow, rerender.ResolvedExport))
            {
                rerendered = await workflowRerender.PersistAsync(
                    rerender.UserId, workflow, rerender.ResolvedExport, rerender.DiscardDraft, candidate, cancellationToken);
                published = new BlueprintPublishedVersion(workflow.CurrentVersion!.Id, workflow.CurrentVersion.VersionNumber);
            }
            await workflowRerender.SaveChangesAsync(cancellationToken);
        }

        await workflowScope.CommitAsync(cancellationToken);
        return new WorkflowRerenderOutcome(rerendered, published);
    }
}
