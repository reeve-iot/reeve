using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintInstallationUpdater(
    ReeveDbContext db,
    BlueprintEntryGate entryGate,
    BlueprintBindingCheck bindingCheck,
    BlueprintWorkflowRerender workflowRerender,
    BlueprintInstallationRerender installationRerender,
    BlueprintInstallHistoryWriter history,
    IAuditWriter auditWriter)
{
    public async Task<UpdateBlueprintResult> UpdateAsync(
        Guid userId, Guid homeId, Guid installationId, bool approveScripts, bool discardDraft,
        CancellationToken cancellationToken)
    {
        var change = await LoadAsync(userId, installationId, approveScripts, "blueprint-update", cancellationToken);
        var installation = change.Installation;
        var gated = change.Gated;

        var newInputDefinitions = BlueprintBindings.ParseInputDefinitions(installation.BlueprintId, gated.ContentJson);
        var existingBindings = BlueprintBindings.ReadStored(installation.InputBindingsJson);

        var missingInputs = newInputDefinitions
            .Where(d => d.Required && d.Default == null && !existingBindings.ContainsKey(d.Name))
            .Select(d => d.Name)
            .ToList();

        if (missingInputs.Count > 0)
        {
            return new UpdateBlueprintResult(
                RequiresNewBindings: true,
                MissingInputNames: missingInputs,
                UpdatedInstallation: null);
        }

        var (retainedBindings, droppedInputs) = BlueprintBindings.RetainDeclared(existingBindings, newInputDefinitions);
        var updatedBindings = BlueprintDefaultBindings.Apply(retainedBindings, newInputDefinitions);

        if (newInputDefinitions.Count > 0 && homeId != Guid.Empty)
            await bindingCheck.EnsureValidAsync(installation.BlueprintId, newInputDefinitions, updatedBindings, homeId, cancellationToken);

        var version = change.Entry.Version;
        var historyRow = await RerenderAsync(change, newInputDefinitions, updatedBindings, discardDraft, cancellationToken);

        var auditMeta = droppedInputs.Count > 0
            ? (object)new { installation.BlueprintId, version, droppedInputs }
            : new { installation.BlueprintId, version };

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.updated", BlueprintInstaller.InstallationAuditEntity, installation.Id, auditMeta),
            cancellationToken);

        await history.PruneAsync(historyRow, installation);

        return new UpdateBlueprintResult(
            RequiresNewBindings: false,
            MissingInputNames: [],
            UpdatedInstallation: BlueprintDtos.ToDto(installation));
    }

    public async Task<BlueprintInstallationDto> RepairAsync(
        Guid userId, Guid homeId, Guid installationId,
        RepairInstallationRequest request, bool approveScripts, bool discardDraft,
        CancellationToken cancellationToken)
    {
        var change = await LoadAsync(userId, installationId, approveScripts, "blueprint-repair", cancellationToken);
        var installation = change.Installation;

        var inputDefinitions = BlueprintBindings.ParseInputDefinitions(installation.BlueprintId, change.Gated.ContentJson);
        var (retainedBindings, droppedInputs) = BlueprintBindings.RetainDeclared(
            BlueprintBindings.Copy(request.InputBindings), inputDefinitions);
        var newBindings = BlueprintDefaultBindings.Apply(retainedBindings, inputDefinitions);

        if (homeId != Guid.Empty)
            await bindingCheck.EnsureValidAsync(installation.BlueprintId, inputDefinitions, newBindings, homeId, cancellationToken);
        else
            BlueprintBindings.EnsureSchemaValid(installation.BlueprintId, inputDefinitions, newBindings);

        var version = change.Entry.Version;
        var previousVersion = installation.InstalledVersion;
        var historyRow = await RerenderAsync(change, inputDefinitions, newBindings, discardDraft, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.repaired", BlueprintInstaller.InstallationAuditEntity, installation.Id,
                droppedInputs.Count > 0
                    ? (object)new { installation.BlueprintId, version, previousVersion, droppedInputs }
                    : new { installation.BlueprintId, version, previousVersion }),
            cancellationToken);

        await history.PruneAsync(historyRow, installation);

        return BlueprintDtos.ToDto(installation);
    }

    private sealed record InstallationChange(
        Guid UserId,
        BlueprintInstallation Installation,
        BlueprintCacheEntry Entry,
        BlueprintGatedContent Gated,
        bool ApproveScripts,
        string Operation);

    private async Task<InstallationChange> LoadAsync(
        Guid userId, Guid installationId, bool approveScripts, string operation, CancellationToken cancellationToken)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var entry = await entryGate.FindAsync(installation.RepositoryId, installation.BlueprintId, cancellationToken);

        var gated = await entryGate.GateAsync(userId, entry, approveScripts, operation, cancellationToken);
        return new InstallationChange(userId, installation, entry, gated, approveScripts, operation);
    }

    private async Task<BlueprintInstall?> RerenderAsync(
        InstallationChange change, IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
        Dictionary<string, object?> bindings, bool discardDraft, CancellationToken cancellationToken)
    {
        var exportDto = change.Gated.Export;
        var resolvedJson = BlueprintBindings.Resolve(exportDto, inputDefinitions, bindings);

        var resolvedExport = exportDto with
        {
            Name = await workflowRerender.NameOrNullAsync(change.Installation.WorkflowId, cancellationToken)
                .ConfigureAwait(false) ?? exportDto.Name,
            DefinitionJson = resolvedJson,
        };
        resolvedExport = await workflowRerender.MigrateAsync(resolvedExport, cancellationToken).ConfigureAwait(false);
        await entryGate.GateResolvedAsync(
            change.UserId, change.Entry, resolvedExport.DefinitionJson, change.ApproveScripts, change.Operation, cancellationToken);

        return await installationRerender.ApplyAsync(
            new BlueprintRerender(
                change.UserId, change.Installation, change.Entry.Version, resolvedExport, discardDraft,
                change.Gated.ContentJson, bindings),
            cancellationToken);
    }
}
