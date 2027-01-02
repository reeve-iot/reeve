using Microsoft.EntityFrameworkCore;
using Reeve.Application;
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

internal sealed class BlueprintRerenderCandidate(Guid versionId)
{
    public Guid VersionId => versionId;

    public string? ReplacedInputs { get; private set; }

    public void Replaces(Workflow workflow) => ReplacedInputs = workflow.CurrentVersion?.InputParametersJson;
}

internal sealed class BlueprintWorkflowRerender(
    WorkflowDbContext workflowDb,
    WorkflowService workflowService,
    WorkflowCompilationService compiler,
    IWorkflowDefinitionSecrets workflowSecrets,
    WorkflowExpressionNames expressionNames,
    ISystemClock clock)
{
    public async Task<string?> NameOrNullAsync(Guid workflowId, CancellationToken cancellationToken) =>
        await workflowDb.Workflows.AsNoTracking()
            .Where(w => w.Id == workflowId)
            .Select(w => w.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<WorkflowExportDto> MigrateAsync(
        Guid userId, WorkflowExportDto export, CancellationToken cancellationToken)
    {
        var migrated = await workflowService.MigrateImportAsync(
            export.DefinitionJson, export.InputParametersJson, export.OutputParametersJson, null, null, cancellationToken)
            .ConfigureAwait(false);
        var named = await expressionNames.ConvertAsync(userId, migrated.DefinitionJson, cancellationToken)
            .ConfigureAwait(false);
        return export with
        {
            DefinitionJson = named.Json,
            InputParametersJson = migrated.InputParametersJson,
            OutputParametersJson = migrated.OutputParametersJson,
        };
    }

    public async Task<BlueprintRerenderCandidate?> CompileChangeAsync(BlueprintRerender rerender, CancellationToken cancellationToken)
    {
        var workflowId = rerender.Installation.WorkflowId;
        var workflow = await workflowDb.Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .FirstOrDefaultAsync(w => w.Id == workflowId, cancellationToken);
        var export = rerender.ResolvedExport;
        if (workflow is null || IsUnchanged(workflow, export) || (workflow.DraftVersionId is not null && !rerender.DiscardDraft))
            return null;

        var definitionJson = DefinitionOf(export);
        ReeveWorkflow.Editor.WorkflowDefinitionAdmission.EnsureReadable(
            definitionJson, export.InputParametersJson, export.OutputParametersJson);
        var candidate = new WorkflowVersion(
            Guid.NewGuid(), workflowId, 0, definitionJson, export.InputParametersJson, export.OutputParametersJson,
            rerender.UserId, clock.UtcNow);
        var verdict = await compiler.EnsureAsync(candidate, null, cancellationToken);
        return verdict.IsValid
            ? new BlueprintRerenderCandidate(candidate.Id)
            : throw new WorkflowDoesNotCompileException(verdict.Diagnostics);
    }

    private static string DefinitionOf(WorkflowExportDto export) =>
        export.DefinitionJson
            ?? throw new InvalidOperationException("A re-rendered blueprint export always carries the definition it rendered.");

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
        BlueprintRerenderCandidate? candidate, CancellationToken cancellationToken)
    {
        if (workflow.DraftVersionId is not null && !discardDraft)
            throw new BlueprintWorkflowDraftWouldBeDiscardedException(workflow.Id);

        var versionId = candidate?.VersionId
            ?? throw new DuplicateResourceException("The workflow changed while its blueprint was being applied. Try again.");
        var now = clock.UtcNow;

        var nextVersionNumber = await workflowDb.WorkflowVersions
            .Where(v => v.WorkflowId == workflow.Id)
            .MaxAsync(v => (int?)v.VersionNumber, cancellationToken) ?? 0;
        nextVersionNumber++;

        var admission = await AdmitAsync(userId, workflow, resolvedExport, DefinitionOf(resolvedExport), cancellationToken);
        var newVersion = new WorkflowVersion(
            versionId, workflow.Id, nextVersionNumber, admission.Definition,
            resolvedExport.InputParametersJson, resolvedExport.OutputParametersJson,
            userId, now, isPublished: true, publishedAtUtc: now);

        workflowDb.WorkflowVersions.Add(newVersion);
        workflow.SetCurrentVersion(newVersion, now);
        workflow.SetDraftVersion(null, now);
        return admission;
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
