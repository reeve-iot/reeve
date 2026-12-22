#pragma warning disable RWMACHINE001
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.PluginAbstractions.Automations;
using Reeve.Application.Automations;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Contracts;
using WorkflowEnabledState = Reeve.Domain.Entities.WorkflowEnabledState;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine;
using Editor = ReeveWorkflow.Editor;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Automations;

public sealed class WorkflowService(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    Editor.IWorkflowEditor editor,
    IWorkflowCatalog catalog,
    ISystemClock clock,
    WorkflowBlockRegistry blockRegistry,
    TriggerPluginRegistry triggerRegistry,
    IAuditWriter auditWriter,
    IDeviceModelRevalidator modelRevalidator,
    IDeviceModelAlerts alerts,
    ReeveWorkflow.Core.Hosting.IWorkflowDefinitionSecrets secrets,
    IChangeLog changeLog,
    Reeve.Application.Configuration.IDeploymentCapabilities capabilities) : IWorkflowService, Reeve.PluginAbstractions.Automations.IWorkflowService
{
    private const string WorkflowVersionEntityType = "WorkflowVersion";
    private const string WorkflowEntityType = "Workflow";
    private const string WorkflowObjectType = "workflow";

    private const int MaxWorkflowNameLength = 200;

    public Task<IReadOnlyCollection<WorkflowSummaryResponse>> GetWorkflowsAsync(Guid userId, CancellationToken cancellationToken = default) =>
        catalog.GetWorkflowsAsync(userId, cancellationToken);

    public Task<WorkflowResponse> GetWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default) =>
        catalog.GetWorkflowAsync(userId, workflowId, cancellationToken);

    public async Task<CreateWorkflowResponse> CreateWorkflowAsync(Guid userId, CreateWorkflowRequest request, CancellationToken cancellationToken = default)
    {
        WorkflowScriptingSwitch.Ensure(capabilities, request.DefinitionJson, "This workflow holds a C# script block and cannot be saved.");
        var folderId = WorkflowFolderMetadata.Read(request.HostMetadata);
        await ValidateFolderAsync(userId, folderId, cancellationToken).ConfigureAwait(false);

        var result = await TranslateAsync(() => editor.CreateAsync(userId, new Editor.CreateWorkflowRequest(
            request.Name, request.Description, request.DefinitionJson,
            request.InputParametersJson, request.OutputParametersJson, WorkflowFolderMetadata.Of(folderId),
            request.ExecutionTimeoutSeconds, request.RetryPolicyJson,
            request.Mode, request.MaxConcurrentRuns, request.MaxQueuedRuns, request.OverflowBehavior,
            CheckpointPolicyJson: request.CheckpointPolicyJson),
            cancellationToken)).ConfigureAwait(false);

        db.WorkflowEnabledStates.Add(new WorkflowEnabledState(result.Workflow.Id, true));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await modelRevalidator.RevalidateObjectAsync(WorkflowObjectType, result.Workflow.Id, [], cancellationToken).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.created", WorkflowEntityType, result.Workflow.Id, new { result.Workflow.Name }), cancellationToken).ConfigureAwait(false);
        await WorkflowSecretBindingAudit.WriteAsync(auditWriter, userId, result.Workflow.Id, result.BoundReferences, result.DroppedReferences, cancellationToken).ConfigureAwait(false);
        if (result is { VersionId: { } versionId, VersionPublished: true })
        {
            await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.version.created", WorkflowVersionEntityType, versionId, new { Id = result.Workflow.Id, result.VersionNumber }), cancellationToken).ConfigureAwait(false);
        }

        return Created(result);
    }

    public async Task<WorkflowEnabledStatesResponse> GetEnabledStatesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var ownedIds = (await catalog.GetWorkflowsAsync(userId, cancellationToken).ConfigureAwait(false)).Select(w => w.Id).ToList();
        var disabled = await db.WorkflowEnabledStates.AsNoTracking()
            .Where(state => !state.IsEnabled && ownedIds.Contains(state.WorkflowId))
            .Select(state => state.WorkflowId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new WorkflowEnabledStatesResponse(disabled);
    }

    public async Task<WorkflowScriptHoldersResponse> GetScriptHoldersAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var candidates = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.Id equals version.WorkflowId
                where workflow.CreatedByUserId == userId
                    && (workflow.CurrentVersionId == version.Id || workflow.DraftVersionId == version.Id)
                    && EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), WorkflowScriptingSwitch.MayHoldPattern)
                select new { workflow.Id, IsPublished = workflow.CurrentVersionId == version.Id, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var holders = candidates.Where(candidate => WorkflowScriptingSwitch.Holds(candidate.DefinitionJson)).ToList();
        return new WorkflowScriptHoldersResponse(
            holders.Where(holder => holder.IsPublished).Select(holder => holder.Id).ToList(),
            holders.Where(holder => !holder.IsPublished).Select(holder => holder.Id).ToList());
    }

    public async Task<WorkflowResponse> SetEnabledAsync(Guid userId, Guid workflowId, bool enabled, CancellationToken cancellationToken = default)
    {
        await EnsureOwnedAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
        var state = await db.WorkflowEnabledStates.FirstOrDefaultAsync(s => s.WorkflowId == workflowId, cancellationToken).ConfigureAwait(false);
        if (state is null)
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, enabled));
        else
            state.SetEnabled(enabled);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.enabled_changed", WorkflowEntityType, workflowId, new { IsEnabled = enabled }), cancellationToken).ConfigureAwait(false);
        return await catalog.GetWorkflowAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UpdateWorkflowResponse> UpdateWorkflowAsync(
        Guid userId, Guid workflowId, UpdateWorkflowRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureOwnedAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
        WorkflowScriptingSwitch.Ensure(capabilities, request.DefinitionJson, "This workflow holds a C# script block and cannot be saved.");
        var folderId = WorkflowFolderMetadata.Read(request.HostMetadata);
        await ValidateFolderAsync(userId, folderId, cancellationToken).ConfigureAwait(false);
        var previousInputs = await ReadShownInputParametersAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
        var devicesBeforeWrite = await ReadReferencedDevicesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var hosts = Seams.ReeveWorkflowEditorTransaction.JoinsAnother(db, workflowDb);
        var revisionBefore = request.AutoPublish ? 0 : await ReadRevisionAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var calledPolicy = await JudgeCalledRunPolicyAsync(userId, workflowId, request, cancellationToken).ConfigureAwait(false);

        var result = await TranslateAsync(() => editor.UpdateAsync(userId, workflowId, new Editor.UpdateWorkflowRequest(
            request.Name, request.Description, request.DefinitionJson,
            request.InputParametersJson, request.OutputParametersJson, WorkflowFolderMetadata.Of(folderId),
            request.ExecutionTimeoutSeconds, request.RetryPolicyJson, request.ChangeMessage, request.AutoPublish,
            request.Mode, request.MaxConcurrentRuns, request.MaxQueuedRuns, request.OverflowBehavior,
            request.CheckpointPolicyJson)
            {
                ExpectedRevision = request.ExpectedRevision,
            },
            cancellationToken)).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.updated", WorkflowEntityType, result.Workflow.Id, new { result.Workflow.Name }), cancellationToken).ConfigureAwait(false);
        await WorkflowSecretBindingAudit.WriteAsync(auditWriter, userId, result.Workflow.Id, result.BoundReferences, result.DroppedReferences, cancellationToken).ConfigureAwait(false);
        if (result is { VersionId: { } versionId, VersionPublished: true })
        {
            await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.version.created", WorkflowVersionEntityType, versionId, new { Id = result.Workflow.Id, result.VersionNumber, Published = true }), cancellationToken).ConfigureAwait(false);
        }

        var judged = !request.AutoPublish && !hosts && result.VersionId is { } written && result.Workflow.DraftVersionId == written
            && await ReadRevisionAsync(workflowId, cancellationToken).ConfigureAwait(false) == revisionBefore + 1;
        var outcome = WorkflowSaveOutcomes.Of(result, request.AutoPublish, judged);
        try
        {
            await modelRevalidator.RevalidateObjectAsync(WorkflowObjectType, workflowId, devicesBeforeWrite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (result.VersionPublished)
                await WorkflowPublishModelRescanner.RescanDependentsAsync(db, modelRevalidator, workflowId, CancellationToken.None).ConfigureAwait(false);
        }
        ThrowIfPublishUnfinished(result, outcome);

        var cascade = result.VersionPublished
            ? await DisableAutomationsBrokenByAsync(workflowId, previousInputs, result.Workflow, cancellationToken).ConfigureAwait(false)
            : null;

        var callerFindings = await ReadCalleePolicyFindingsAsync(workflowId, request.DefinitionJson, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CompilationDiagnostic> shown =
            [.. result.Diagnostics, .. calledPolicy, .. callerFindings.Where(finding => !result.Diagnostics.Any(held => SameSite(held, finding)))];
        return new UpdateWorkflowResponse(result.Workflow, cascade, outcome, result.VersionId, result.VersionNumber,
            CompilationDiagnosticResponses.From(shown));
    }

    private async Task<IReadOnlyList<CompilationDiagnostic>> JudgeCalledRunPolicyAsync(
        Guid userId, Guid workflowId, UpdateWorkflowRequest request, CancellationToken cancellationToken)
    {
        var timeout = TimeoutOf(request.ExecutionTimeoutSeconds);
        var attempts = AttemptsOf(request.RetryPolicyJson);
        if (timeout is null && attempts is null)
            return [];

        var others = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.Id equals version.WorkflowId
                where workflow.Id != workflowId && workflow.CreatedByUserId == userId
                    && (workflow.CurrentVersionId == version.Id || workflow.DraftVersionId == version.Id)
                    && EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), $"%{WorkflowGraphHelpers.SubWorkflowBlockTypeId}%")
                select new { workflow.Name, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var callers = others
            .Where(other => SubWorkflowReferences.Read(other.DefinitionJson).Contains(workflowId))
            .Select(other => $"'{other.Name}'")
            .Distinct()
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (callers.Count == 0)
            return [];

        var present = await workflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflow.Id == workflowId)
            .Select(workflow => new { workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson })
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        var message = $"This workflow is called by {string.Join(", ", callers)}, and a called workflow may not have an execution timeout or a "
            + "retry policy of more than one attempt. Remove the setting here, or set 'timeoutSeconds', 'retryCount' and "
            + "'retryEnabled' on the call node of each calling workflow instead.";
        var introduced = (timeout is not null && timeout != TimeoutOf(present.ExecutionTimeoutSeconds))
            || (attempts is not null && attempts != AttemptsOf(present.RetryPolicyJson));
        return introduced
            ? throw new WorkflowSaveRefusedException(message, MachineLinkRules.CalleeRunPolicy)
            : [new CompilationDiagnostic(MachineLinkRules.CalleeRunPolicy, message)];
    }

    private static int? TimeoutOf(int? executionTimeoutSeconds) => executionTimeoutSeconds > 0 ? executionTimeoutSeconds : null;

    private int? AttemptsOf(string? retryPolicyJson) =>
        WorkflowRunAttempt.AttemptsAllowed(
            WorkflowRunAttempt.ParseRetryPolicy(retryPolicyJson, WorkflowGraphHelpers.JsonOptions, NullLogger.Instance)) is > 1 and var attempts
            ? attempts
            : null;

    private async Task<IReadOnlyList<CompilationDiagnostic>> ReadCalleePolicyFindingsAsync(
        Guid workflowId, string definitionJson, CancellationToken cancellationToken)
    {
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions)!;
        var refusals = await CalledRunPolicies.FindAsync(workflowDb, workflowId, definition, cancellationToken).ConfigureAwait(false);
        return [.. refusals.Select(refusal => new CompilationDiagnostic(
            refusal.Code, refusal.Message, refusal.Site.NodeId, CanvasPath: CanvasPathOf(refusal.Site)))];
    }

    private static IReadOnlyList<CanvasPathSegment> CanvasPathOf(MachineNodePath site) =>
        [.. site.Segments.Zip(site.Segments.Skip(1), (parent, child) => new CanvasPathSegment(parent.NodeId, child.Branch!))];

    private static bool SameSite(CompilationDiagnostic held, CompilationDiagnostic finding) =>
        held.RuleId == finding.RuleId && held.NodeId == finding.NodeId
        && (held.CanvasPath ?? []).SequenceEqual(finding.CanvasPath ?? []);

    private static CreateWorkflowResponse Created(Editor.WorkflowEditResult result)
    {
        var outcome = WorkflowSaveOutcomes.Of(result, publishAsked: true, judgedUnlessRefused: false);
        ThrowIfPublishUnfinished(result, outcome);
        return new CreateWorkflowResponse(result.Workflow, outcome, result.VersionId, result.VersionNumber,
            CompilationDiagnosticResponses.From(result.Diagnostics))
        {
            DroppedSecrets = DroppedWorkflowSecretResponse.From(result.DroppedSecrets),
        };
    }

    private static void ThrowIfPublishUnfinished(Editor.WorkflowEditResult result, WorkflowSaveOutcome outcome)
    {
        if (outcome == WorkflowSaveOutcome.PublishDeferred && result.Fault is { } fault)
            throw new WorkflowSaveNotPublishedException(
                new CreateWorkflowResponse(result.Workflow, outcome, result.VersionId, result.VersionNumber, [])
                {
                    DroppedSecrets = DroppedWorkflowSecretResponse.From(result.DroppedSecrets),
                }, fault);
    }

    private async Task<IReadOnlyCollection<Guid>> ReadReferencedDevicesAsync(Guid workflowId, CancellationToken cancellationToken) =>
        modelRevalidator is null ? [] : await modelRevalidator.ReadReferencedDeviceIdsAsync(WorkflowObjectType, workflowId, cancellationToken).ConfigureAwait(false);

    private Task<int> ReadRevisionAsync(Guid workflowId, CancellationToken cancellationToken) =>
        workflowDb.Workflows.AsNoTracking().Where(w => w.Id == workflowId).Select(w => w.Revision)
            .SingleAsync(cancellationToken);

    public async Task DeleteWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
    {
        await EnsureOwnedAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);

        var hasAutomations = await db.Automations.AnyAsync(a => a.WorkflowId == workflowId, cancellationToken).ConfigureAwait(false);
        if (hasAutomations)
            throw new WorkflowInUseException(workflowId);

        var installationCount = await db.BlueprintInstallations.CountAsync(i => i.WorkflowId == workflowId, cancellationToken).ConfigureAwait(false);
        if (installationCount > 0)
            throw new WorkflowHasBlueprintInstallationException(workflowId, installationCount);

        var devicesBeforeWrite = await ReadReferencedDevicesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var handover = ConfigWrite.Adopt(transaction);
        var result = await TranslateAsync(() => editor.DeleteAsync(userId, workflowId, cancellationToken)).ConfigureAwait(false);
        db.AuditEntries.Add(AuditWriter.Entity(
            new AuditEntry(userId, WorkflowDeleteAuditMetadata.EventType, WorkflowDeleteAuditMetadata.Scope,
                result.Workflow.Id, WorkflowDeleteAuditMetadata.For(result.Workflow.Id)), clock.UtcNow));
        var deleteAudit = db.ChangeTracker.Entries<Reeve.Domain.Entities.AuditEntry>()
            .Single(entry => entry.State == EntityState.Added && entry.Entity.EventType == WorkflowDeleteAuditMetadata.EventType);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            deleteAudit.State = EntityState.Detached;
            throw;
        }
        await handover.AppendAsync(changeLog, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await modelRevalidator.RevalidateObjectAsync(WorkflowObjectType, workflowId, devicesBeforeWrite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await modelRevalidator.RevalidateCallersOfWorkflowAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
            await modelRevalidator.ReapplyBlockingAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
        }

    }

    public Task<IReadOnlyCollection<WorkflowBlockTypeResponse>> GetBlockTypesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(ReeveWorkflow.Core.Catalog.WorkflowBlockDescription.Describe(blockRegistry.GetAll()));

    public Task<WorkflowScriptingMetadataResponse> GetScriptingMetadataAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Scripting.WorkflowScriptingMetadata.Get());

    public Task<IReadOnlyCollection<TriggerTypeResponse>> GetTriggerTypesAsync(CancellationToken cancellationToken = default)
    {
        var types = triggerRegistry.GetAll().Select(f => new TriggerTypeResponse(
            f.TriggerTypeId, f.DisplayName, f.Description,
            f.ConfigurationSchema.Select(c => c.ToResponse()).ToArray()
        )).ToArray();

        return Task.FromResult<IReadOnlyCollection<TriggerTypeResponse>>(types);
    }

    public async Task<IReadOnlyCollection<ExpressionContextSchemaNode>> GetTriggerPayloadSchemaAsync(
        Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
    {
        var owned = await workflowDb.Workflows
            .AsNoTracking()
            .AnyAsync(w => w.Id == workflowId && w.CreatedByUserId == userId, cancellationToken)
            .ConfigureAwait(false);
        if (!owned)
            return [];

        var triggerTypeIds = await db.AutomationTriggers
            .AsNoTracking()
            .Where(t => t.Automation.WorkflowId == workflowId)
            .Select(t => t.TriggerTypeId)
            .Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (triggerTypeIds.Count == 0)
            return [];

        var declared = new List<ExpressionContextSchemaNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typeId in triggerTypeIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            var factory = triggerRegistry.Find(typeId);
            if (factory is null)
                continue;

            foreach (var field in factory.FirePayloadSchema)
            {
                if (TriggerPayloadField.ReservedNames.Contains(field.Name) || !seen.Add(field.Name))
                    continue;
                declared.Add(
                    new ExpressionContextSchemaNode(field.Name, field.Type, null) { Description = field.Description });
            }
        }

        return
        [
            .. declared,
            new ExpressionContextSchemaNode(TriggerPayloadField.ReservedId, "String", null)
            {
                Description = TriggerPayloadField.ReservedIdDescription,
            },
            new ExpressionContextSchemaNode(TriggerPayloadField.ReservedFiredAt, "DateTime", null)
            {
                Description = TriggerPayloadField.ReservedFiredAtDescription,
            },
        ];
    }

    public async Task EnsureOwnedAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken)
    {
        var owned = await workflowDb.Workflows
            .AsNoTracking()
            .AnyAsync(w => w.Id == workflowId && w.CreatedByUserId == userId, cancellationToken)
            .ConfigureAwait(false);
        if (!owned)
            throw new WorkflowNotFoundException(workflowId);
    }

    private async Task ValidateFolderAsync(Guid userId, Guid? folderId, CancellationToken cancellationToken)
    {
        if (folderId.HasValue)
        {
            var folderExists = await db.AutomationFolders
                .AnyAsync(f => f.Id == folderId.Value && f.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false);
            if (!folderExists)
                throw FolderRefusal(new AutomationFolderNotFoundException(folderId.Value));
        }
    }

    private Task<string?> ReadShownInputParametersAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken) =>
#pragma warning disable CS8602 // Both navigations are null-checked in the projection, which EF translates as written.
        workflowDb.Workflows
            .AsNoTracking()
            .Where(w => w.Id == workflowId && w.CreatedByUserId == userId)
            .Select(w => w.CurrentVersion != null ? w.CurrentVersion.InputParametersJson
                : w.DraftVersion != null ? w.DraftVersion.InputParametersJson : null)
            .FirstOrDefaultAsync(cancellationToken);
#pragma warning restore CS8602

    private async Task<CascadeValidationResult?> DisableAutomationsBrokenByAsync(
        Guid workflowId, string? previousInputs, WorkflowResponse published, CancellationToken cancellationToken)
    {
        var change = WorkflowInputSignatureChange.Between(previousInputs, published.InputParametersJson);
        if (change.IsEmpty)
            return null;

        var dependentAutomations = await db.Automations.Where(a => a.WorkflowId == workflowId).ToListAsync(cancellationToken).ConfigureAwait(false);

        var now = clock.UtcNow;
        var disabled = new List<DisabledAutomationInfo>();
        await using (var write = await AutomationRowWrite.BeginAsync(db, dependentAutomations.Select(a => a.Id).ToList(), cancellationToken).ConfigureAwait(false))
        {
            var changed = false;
            foreach (var automation in dependentAutomations.Where(a => a.WorkflowId == workflowId && (a.IsEnabled || a.ModelResumeEligible)))
            {
                if (change.BreakageFor(automation.InputParametersJson) is not { } reason)
                    continue;
                changed = true;
                if (!automation.IsEnabled)
                {
                    AutomationModelBlock.ClearResumeMarker(db, automation);
                    continue;
                }

                automation.DisableForWorkflowInputs(now, previousInputs, reason);
                AutomationModelBlock.ClearResumeMarker(db, automation);
                disabled.Add(new DisabledAutomationInfo(automation.Id, automation.Name, reason));
            }

            if (!changed)
                return null;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (disabled.Count == 0)
            return null;

        await alerts.AutomationsDisabledAsync(disabled.Select(item => new DisabledAutomation(item.AutomationId, item.AutomationName, item.Reason)),
            Reeve.Domain.Entities.AutomationDisabledReasons.WorkflowInputsChanged, workflowId, cancellationToken).ConfigureAwait(false);
        return new CascadeValidationResult(true, disabled);
    }

    public async Task<WorkflowExportDto> ExportWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
    {
        var workflow = await workflowDb.Workflows
            .Include(w => w.CurrentVersion)
            .Include(w => w.DraftVersion)
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == workflowId && w.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowNotFoundException(workflowId);
        var shown = workflow.CurrentVersion ?? workflow.DraftVersion;

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.exported", WorkflowEntityType, workflow.Id, new { workflow.Name }), cancellationToken).ConfigureAwait(false);

        return new WorkflowExportDto(
            SchemaVersion: "1.0",
            ExportedAtUtc: clock.UtcNow,
            Name: workflow.Name,
            Description: workflow.Description,
            DefinitionJson: shown?.DefinitionJson is { } definition ? secrets.Mask(definition) : null,
            InputParametersJson: shown?.InputParametersJson,
            OutputParametersJson: shown?.OutputParametersJson,
            ExecutionTimeoutSeconds: workflow.ExecutionTimeoutSeconds,
            RetryPolicyJson: workflow.RetryPolicyJson)
        {
            CheckpointPolicyJson = workflow.CheckpointPolicyJson,
        };
    }

    public async Task<WorkflowImportValidationResult> ValidateWorkflowImportAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson,
        CancellationToken cancellationToken = default)
    {
        var migrated = await MigrateImportAsync(definitionJson, inputParametersJson, outputParametersJson, null, null, cancellationToken)
            .ConfigureAwait(false);
        return new WorkflowImportValidationResult(
            migrated.MissingBlockTypeIds, migrated.UnmappedDeviceIds, migrated.UnmappedRoomIds, migrated.MissingWorkflowIds);
    }

    internal Task<WorkflowImportMigrated> MigrateImportAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson,
        IReadOnlyDictionary<string, string>? deviceMapping, IReadOnlyDictionary<string, string>? roomMapping,
        CancellationToken cancellationToken) =>
        new WorkflowImportMigration(catalog).MigrateAsync(
            definitionJson, inputParametersJson, outputParametersJson, deviceMapping, roomMapping, cancellationToken);

    public static void EnsureImportWellFormed(
        [NotNull] string? definitionJson, string? inputParametersJson, string? outputParametersJson)
    {
        Editor.WorkflowDefinitionAdmission.Ensure(definitionJson, inputParametersJson, outputParametersJson);
        ArgumentNullException.ThrowIfNull(definitionJson);
        var check = PortTypeNameCheck.Check(definitionJson, inputParametersJson, outputParametersJson);
        if (!check.IsWellFormed)
            throw new InvalidWorkflowDefinitionException(string.Join(" ", check.Diagnostics.Select(d => d.Message)));
    }

    public async Task<CreateWorkflowResponse> ImportWorkflowAsync(Guid userId, WorkflowImportRequest request, CancellationToken cancellationToken = default)
    {
        var definition = request.Definition;
        WorkflowScriptingSwitch.Ensure(capabilities, definition.DefinitionJson, "This workflow holds a C# script block and cannot be imported.");
        var effectiveDeviceMapping = request.DeviceIdMapping?
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var effectiveRoomMapping = request.RoomIdMapping?
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var migrated = await MigrateImportAsync(
            definition.DefinitionJson, definition.InputParametersJson, definition.OutputParametersJson,
            effectiveDeviceMapping, effectiveRoomMapping, cancellationToken).ConfigureAwait(false);
        if (migrated.MissingBlockTypeIds.Count > 0)
            throw new WorkflowImportMissingBlockTypesException(migrated.MissingBlockTypeIds);
        var missingWorkflowIds = migrated.MissingWorkflowIds.Where(id => !BundleImportedWorkflows.Holds(id)).ToArray();
        if (missingWorkflowIds.Length > 0)
            throw new WorkflowImportMissingWorkflowsException(missingWorkflowIds);

        var unmappedDevices = migrated.UnmappedDeviceIds;
        var unmappedRooms = migrated.UnmappedRoomIds;

        var name = !string.IsNullOrWhiteSpace(request.OverrideName) ? request.OverrideName : definition.Name;

        if (name is { Length: > MaxWorkflowNameLength })
            throw new WorkflowValidationException($"Workflow name must be {MaxWorkflowNameLength} characters or fewer.");

        var hasUnmappedRefs = unmappedDevices.Count > 0 || unmappedRooms.Count > 0;
        var importWarningsJson = hasUnmappedRefs
            ? JsonSerializer.Serialize(new { unmappedDeviceIds = unmappedDevices, unmappedRoomIds = unmappedRooms })
            : null;

        await ValidateFolderAsync(userId, request.FolderId, cancellationToken).ConfigureAwait(false);

        var result = await TranslateAsync(() => editor.CreateAsync(userId, new Editor.CreateWorkflowRequest(
            name,
            definition.Description,
            migrated.DefinitionJson,
            migrated.InputParametersJson,
            migrated.OutputParametersJson,
            WorkflowFolderMetadata.Of(request.FolderId),
            definition.ExecutionTimeoutSeconds,
            definition.RetryPolicyJson,
            definition.Mode,
            definition.MaxConcurrentRuns,
            definition.MaxQueuedRuns,
            definition.OverflowBehavior,
            ImportWarningsJson: importWarningsJson,
            CheckpointPolicyJson: definition.CheckpointPolicyJson,
            Origin: ReeveWorkflow.Core.Hosting.WorkflowDefinitionOrigin.Imported),
            cancellationToken)).ConfigureAwait(false);

        db.WorkflowEnabledStates.Add(new WorkflowEnabledState(result.Workflow.Id, !hasUnmappedRefs));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.imported", WorkflowEntityType, result.Workflow.Id, new { result.Workflow.Name }), cancellationToken).ConfigureAwait(false);
        await WorkflowSecretBindingAudit.WriteAsync(auditWriter, userId, result.Workflow.Id, result.BoundReferences, result.DroppedReferences, cancellationToken).ConfigureAwait(false);

        return Created(result);
    }

    public Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(Guid userId, Guid workflowId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default) =>
        catalog.GetExecutionsAsync(userId, workflowId, hasErrors, status, cancellationToken);

    public Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(
        Guid userId, Guid workflowId, int skip = 0, int take = 50,
        bool? hasErrors = null, string? status = null,
        CancellationToken cancellationToken = default) =>
        catalog.GetExecutionsPagedAsync(userId, workflowId, skip, take, hasErrors, status, cancellationToken);

    public Task<WorkflowExecutionDetailResponse> GetExecutionAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
        catalog.GetExecutionAsync(userId, workflowId, executionId, cancellationToken);

    public Task<IReadOnlyCollection<WorkflowExecutionStepResponse>> GetExecutionReplayAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default) =>
        catalog.GetExecutionReplayAsync(userId, workflowId, executionId, cancellationToken);

    public Task<IReadOnlyCollection<WorkflowVersionSummaryResponse>> GetWorkflowVersionsAsync(Guid userId, Guid workflowId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default) =>
        catalog.GetWorkflowVersionsAsync(userId, workflowId, page, pageSize, cancellationToken);

    public Task<WorkflowVersionResponse> GetWorkflowVersionAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default) =>
        catalog.GetWorkflowVersionAsync(userId, workflowId, versionNumber, cancellationToken);

    public async Task<WorkflowResponse> PublishWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default)
    {
        if (!capabilities.IsOn(CapabilitySwitches.CSharpScripting))
        {
            var draft = await workflowDb.WorkflowVersions.AsNoTracking()
                .Where(v => workflowDb.Workflows.Any(w => w.Id == workflowId && w.CreatedByUserId == userId && w.DraftVersionId == v.Id))
                .Select(v => v.DefinitionJson)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            WorkflowScriptingSwitch.Ensure(capabilities, draft, "This workflow holds a C# script block and cannot be published.");
        }

        var previousInputs = await ReadShownInputParametersAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
        var devicesBeforeWrite = await ReadReferencedDevicesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var result = await TranslateAsync(() => editor.PublishAsync(userId, workflowId, cancellationToken)).ConfigureAwait(false);
        await WorkflowPublishModelRescanner.RescanAsync(db, modelRevalidator, workflowId, devicesBeforeWrite, cancellationToken).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.version.published", WorkflowVersionEntityType, result.VersionId!.Value, new { Id = result.Workflow.Id, result.VersionNumber }), cancellationToken).ConfigureAwait(false);

        await DisableAutomationsBrokenByAsync(workflowId, previousInputs, result.Workflow, cancellationToken).ConfigureAwait(false);

        return result.Workflow;
    }

    public async Task<WorkflowResponse> RollbackWorkflowAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default)
    {
        if (!capabilities.IsOn(CapabilitySwitches.CSharpScripting))
        {
            var target = await workflowDb.WorkflowVersions.AsNoTracking()
                .Where(v => v.WorkflowId == workflowId && v.VersionNumber == versionNumber
                    && workflowDb.Workflows.Any(w => w.Id == workflowId && w.CreatedByUserId == userId))
                .Select(v => v.DefinitionJson)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            WorkflowScriptingSwitch.Ensure(capabilities, target, "This version holds a C# script block and cannot be restored.");
        }

        var previousVersionNumber = await workflowDb.Workflows
            .AsNoTracking()
            .Where(w => w.Id == workflowId && w.CreatedByUserId == userId)
            .Select(w => (int?)w.CurrentVersion!.VersionNumber)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var previousInputs = await ReadShownInputParametersAsync(userId, workflowId, cancellationToken).ConfigureAwait(false);
        var devicesBeforeWrite = await ReadReferencedDevicesAsync(workflowId, cancellationToken).ConfigureAwait(false);

        var result = await TranslateAsync(() => editor.RollbackAsync(userId, workflowId, versionNumber, cancellationToken)).ConfigureAwait(false);
        if (!result.VersionPublished)
        {
            await WorkflowSecretBindingAudit.WriteAsync(auditWriter, userId, result.Workflow.Id, result.BoundReferences, result.DroppedReferences, cancellationToken).ConfigureAwait(false);
            throw new WorkflowDoesNotCompileException(result.Diagnostics);
        }

        await WorkflowPublishModelRescanner.RescanAsync(db, modelRevalidator, workflowId, devicesBeforeWrite, cancellationToken).ConfigureAwait(false);

        await auditWriter.WriteAsync(new AuditEntry(userId, "workflow.version.rolledback", WorkflowVersionEntityType, result.VersionId!.Value, new { Id = result.Workflow.Id, From = previousVersionNumber, To = versionNumber, NewVersion = result.VersionNumber }), cancellationToken).ConfigureAwait(false);
        await WorkflowSecretBindingAudit.WriteAsync(auditWriter, userId, result.Workflow.Id, result.BoundReferences, result.DroppedReferences, cancellationToken).ConfigureAwait(false);

        await DisableAutomationsBrokenByAsync(workflowId, previousInputs, result.Workflow, cancellationToken).ConfigureAwait(false);

        return result.Workflow;
    }

    public Task<WorkflowDiffResponse> DiffVersionsAsync(Guid userId, Guid workflowId, int versionA, int versionB, CancellationToken cancellationToken = default) =>
        catalog.DiffVersionsAsync(userId, workflowId, versionA, versionB, cancellationToken);

    private static async Task<Editor.WorkflowEditResult> TranslateAsync(Func<Task<Editor.WorkflowEditResult>> write)
    {
        try
        {
            return await write().ConfigureAwait(false);
        }
        catch (Editor.NoDraftVersionToPublishException exception)
        {
            throw new NoDraftVersionToPublishException(exception.WorkflowId);
        }
        catch (Editor.CannotRollbackToActiveVersionException exception)
        {
            throw new CannotRollbackToActiveVersionException(exception.VersionNumber);
        }
        catch (Editor.WorkflowHasActiveExecutionsException exception)
        {
            throw new WorkflowHasActiveExecutionsException(exception.WorkflowId, exception.ActiveExecutionCount);
        }
        catch (Editor.InvalidWorkflowEditRequestException exception)
        {
            throw exception.Code is { } code
                ? new WorkflowSaveRefusedException(exception.Message, code)
                : new WorkflowValidationException(exception.Message);
        }
        catch (Editor.WorkflowVersionConflictException exception)
        {
            throw new DuplicateResourceException(exception.Message);
        }
        catch (AutomationFolderNotFoundException exception)
        {
            throw FolderRefusal(exception);
        }
    }

    private static WorkflowSaveRefusedException FolderRefusal(AutomationFolderNotFoundException notFound) =>
        new(notFound.Message, WorkflowFolderRefusalCodes.FolderNotFound);

    async Task<Reeve.Contracts.Automations.WorkflowCreateResult> Reeve.PluginAbstractions.Automations.IWorkflowService.CreateWorkflowAsync(Guid userId, Reeve.Contracts.Automations.NewWorkflow request, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await CreateWorkflowAsync(userId, PluginFacadeRecordMapper.ToDto(request), cancellationToken));

    async Task<Reeve.Contracts.Automations.WorkflowUpdateResult> Reeve.PluginAbstractions.Automations.IWorkflowService.UpdateWorkflowAsync(Guid userId, Guid workflowId, Reeve.Contracts.Automations.WorkflowUpdate request, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await UpdateWorkflowAsync(userId, workflowId, PluginFacadeRecordMapper.ToDto(request), cancellationToken));

    async Task<IReadOnlyCollection<Reeve.Contracts.Automations.TriggerType>> Reeve.PluginAbstractions.Automations.IWorkflowService.GetTriggerTypesAsync(CancellationToken cancellationToken) =>
        (await GetTriggerTypesAsync(cancellationToken)).ToRecords();

    async Task<IReadOnlyCollection<Reeve.Contracts.Automations.ExpressionSchemaNode>> Reeve.PluginAbstractions.Automations.IWorkflowService.GetTriggerPayloadSchemaAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken) =>
        (await GetTriggerPayloadSchemaAsync(userId, workflowId, cancellationToken)).ToRecords();

    async Task<Reeve.Contracts.Automations.WorkflowImportRequirements> Reeve.PluginAbstractions.Automations.IWorkflowService.ValidateWorkflowImportAsync(string? definitionJson, string? inputParametersJson, string? outputParametersJson, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await ValidateWorkflowImportAsync(definitionJson, inputParametersJson, outputParametersJson, cancellationToken));

    async Task<Reeve.Contracts.Automations.WorkflowCreateResult> Reeve.PluginAbstractions.Automations.IWorkflowService.ImportWorkflowAsync(Guid userId, Reeve.Contracts.Automations.WorkflowImport request, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await ImportWorkflowAsync(userId, PluginFacadeRecordMapper.ToDto(request), cancellationToken));
}
