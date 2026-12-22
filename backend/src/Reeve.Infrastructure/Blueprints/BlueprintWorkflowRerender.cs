#pragma warning disable RWMACHINE001
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintWorkflowRerender(
    WorkflowDbContext workflowDb,
    WorkflowService workflowService,
    WorkflowCompilationService compiler,
    IWorkflowDefinitionSecrets workflowSecrets,
    ISystemClock clock)
{
    public async Task<string?> NameOrNullAsync(Guid workflowId, CancellationToken cancellationToken) =>
        await workflowDb.Workflows.AsNoTracking()
            .Where(w => w.Id == workflowId)
            .Select(w => w.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<WorkflowExportDto> MigrateAsync(WorkflowExportDto export, CancellationToken cancellationToken)
    {
        var migrated = await workflowService.MigrateImportAsync(
            export.DefinitionJson, export.InputParametersJson, export.OutputParametersJson, null, null, cancellationToken)
            .ConfigureAwait(false);
        return export with
        {
            DefinitionJson = migrated.DefinitionJson,
            InputParametersJson = migrated.InputParametersJson,
            OutputParametersJson = migrated.OutputParametersJson,
        };
    }

    public async Task<Workflow?> BumpAndLoadAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var bumped = await workflowDb.Workflows
            .Where(w => w.Id == workflowId)
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.Revision, w => w.Revision + 1), cancellationToken);
        if (bumped == 0)
            return null;

        return await workflowDb.Workflows
            .Include(w => w.CurrentVersion)
            .FirstAsync(w => w.Id == workflowId, cancellationToken);
    }

    public static bool IsUnchanged(Workflow workflow, WorkflowExportDto resolvedExport) =>
        workflow.CurrentVersion is { } current &&
        BlueprintDefinitionJson.Same(current.DefinitionJson, resolvedExport.DefinitionJson) &&
        BlueprintDefinitionJson.Same(current.InputParametersJson, resolvedExport.InputParametersJson) &&
        BlueprintDefinitionJson.Same(current.OutputParametersJson, resolvedExport.OutputParametersJson);

    public async Task<WorkflowSecretAdmission> PersistAsync(
        Guid userId, Workflow workflow, WorkflowExportDto resolvedExport, bool discardDraft,
        CancellationToken cancellationToken)
    {
        if (workflow.DraftVersionId is not null && !discardDraft)
            throw new BlueprintWorkflowDraftWouldBeDiscardedException(workflow.Id);

        var now = clock.UtcNow;

        var nextVersionNumber = await workflowDb.WorkflowVersions
            .Where(v => v.WorkflowId == workflow.Id)
            .MaxAsync(v => (int?)v.VersionNumber, cancellationToken) ?? 0;
        nextVersionNumber++;

        var definitionJson = resolvedExport.DefinitionJson
            ?? throw new InvalidOperationException("A re-rendered blueprint export always carries the definition it rendered.");
        var admission = await AdmitAsync(userId, workflow, resolvedExport, definitionJson, cancellationToken);
        var newVersion = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, nextVersionNumber, admission.Definition,
            resolvedExport.InputParametersJson, resolvedExport.OutputParametersJson,
            userId, now, isPublished: true, publishedAtUtc: now);

        var verdict = await compiler.EnsureAsync(newVersion, null, cancellationToken);
        if (!verdict.IsValid)
            throw new WorkflowDoesNotCompileException(verdict.Diagnostics);
        await RefuseIntroducedCalleeRunPoliciesAsync(workflow, newVersion.DefinitionJson, cancellationToken);

        workflowDb.WorkflowVersions.Add(newVersion);
        workflow.SetCurrentVersion(newVersion, now);
        workflow.SetDraftVersion(null, now);
        return admission;
    }

    private async Task RefuseIntroducedCalleeRunPoliciesAsync(Workflow workflow, string definitionJson, CancellationToken cancellationToken)
    {
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions)!;
        var refusals = await CalledRunPolicies.FindAsync(workflowDb, workflow.Id, definition, cancellationToken);
        var alreadyCalled = SubWorkflowReferences.Read(workflow.CurrentVersion?.DefinitionJson);
        if (refusals.FirstOrDefault(refusal => !alreadyCalled.Contains(refusal.CalleeWorkflowId)) is { } introduced)
            throw new WorkflowSaveRefusedException(introduced.Message, introduced.Code);
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken) => workflowDb.SaveChangesAsync(cancellationToken);

    private async Task<WorkflowSecretAdmission> AdmitAsync(
        Guid userId, Workflow workflow, WorkflowExportDto resolvedExport, string definitionJson, CancellationToken cancellationToken)
    {
        ReeveWorkflow.Editor.WorkflowDefinitionAdmission.EnsureReadable(
            definitionJson, resolvedExport.InputParametersJson, resolvedExport.OutputParametersJson);
        try
        {
            return await workflowSecrets.AdmitAsync(
                new WorkflowSecretSave(userId, workflow.Id, WorkflowDefinitionOrigin.Edited),
                workflow.CurrentVersion?.DefinitionJson, definitionJson, cancellationToken);
        }
        catch (WorkflowSecretSaveRefusedException refusal)
        {
            throw new WorkflowSaveRefusedException(refusal.Message, refusal.Code);
        }
    }
}
