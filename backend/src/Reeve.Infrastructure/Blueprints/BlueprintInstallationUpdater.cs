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

        var inputs = await CarryBindingsAsync(change, homeId, supplied: null, cancellationToken);

        if (inputs.Missing.Count > 0)
        {
            return new UpdateBlueprintResult(
                RequiresNewBindings: true,
                MissingInputNames: inputs.Missing,
                UpdatedInstallation: null);
        }

        var droppedInputs = inputs.Dropped;
        var version = change.Version;
        var rerendered = await RerenderAsync(change, inputs.Definitions, inputs.Bindings, discardDraft, cancellationToken);

        var auditMeta = droppedInputs.Count > 0
            ? (object)new { installation.BlueprintId, version, droppedInputs }
            : new { installation.BlueprintId, version };

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.updated", BlueprintAuditEntities.Installation, installation.Id, auditMeta),
            CancellationToken.None);

        await history.PruneAsync(rerendered.HistoryRow, installation);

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

        var version = change.Version;
        var previousVersion = installation.InstalledVersion;
        var rerendered = await RerenderAsync(change, inputDefinitions, newBindings, discardDraft, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.repaired", BlueprintAuditEntities.Installation, installation.Id,
                droppedInputs.Count > 0
                    ? (object)new { installation.BlueprintId, version, previousVersion, droppedInputs }
                    : new { installation.BlueprintId, version, previousVersion }),
            CancellationToken.None);

        await history.PruneAsync(rerendered.HistoryRow, installation);

        return BlueprintDtos.ToDto(installation);
    }

    public async Task<BlueprintRollbackResponse> RollbackAsync(
        Guid userId, Guid homeId, Guid repoId, string blueprintId, BlueprintRollbackRequest request,
        bool approveScripts, bool discardDraft, CancellationToken cancellationToken)
    {
        var installation = await FindForRollbackAsync(userId, repoId, blueprintId, request.InstallationId, cancellationToken);
        var change = await LoadStoredAsync(userId, installation, request.Version, approveScripts, cancellationToken);
        var inputs = await CarryRollbackBindingsAsync(change, homeId, request.InputBindings, cancellationToken);
        var workflowName = await workflowRerender.NameOrNullAsync(installation.WorkflowId, cancellationToken)
            ?? change.Gated.Export.Name;

        var fromVersion = installation.InstalledVersion;
        var rerendered = await RerenderAsync(change, inputs.Definitions, inputs.Bindings, discardDraft, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.rolled_back", BlueprintAuditEntities.Installation, installation.Id,
                new { repositoryId = repoId, blueprintSlug = blueprintId, fromVersion, toVersion = request.Version, droppedInputs = inputs.Dropped }),
            CancellationToken.None);

        await history.PruneAsync(rerendered.HistoryRow, installation);

        return new BlueprintRollbackResponse(
            installation.WorkflowId,
            workflowName,
            fromVersion,
            request.Version,
            rerendered.Published is null ? WorkflowSaveOutcome.Unchanged : WorkflowSaveOutcome.Published,
            rerendered.Published?.Id,
            rerendered.Published?.VersionNumber,
            []);
    }

    private async Task<BlueprintInstallation> FindForRollbackAsync(
        Guid userId, Guid repoId, string blueprintId, Guid? installationId, CancellationToken cancellationToken)
    {
        var candidates = db.BlueprintInstallations
            .Where(i => i.InstalledByUserId == userId && i.RepositoryId == repoId && i.BlueprintId == blueprintId);

        if (installationId is { } named)
        {
            return await candidates.FirstOrDefaultAsync(i => i.Id == named, cancellationToken)
                ?? throw new BlueprintInstallationNotFoundException(named);
        }

        var all = await candidates.ToListAsync(cancellationToken);
        return all.Count switch
        {
            0 => throw new BlueprintNotFoundException(blueprintId),
            1 => all[0],
            _ => throw new BlueprintRollbackInstallationRequiredException(blueprintId, all.Count),
        };
    }

    private async Task<InstallationChange> LoadStoredAsync(
        Guid userId, BlueprintInstallation installation, string version, bool approveScripts,
        CancellationToken cancellationToken)
    {
        var stored = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId && i.RepositoryId == installation.RepositoryId
                && i.BlueprintSlug == installation.BlueprintId && i.Version == version)
            .OrderByDescending(i => i.InstalledAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BlueprintRollbackVersionNotFoundException(installation.BlueprintId, version);

        var repository = await db.BlueprintRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == installation.RepositoryId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(installation.RepositoryId);

        var snapshot = await history.ReadSnapshotAsync(stored, cancellationToken);
        var gate = new BlueprintGateRequest(
            userId, installation.BlueprintId, repository.TrustLevel, approveScripts, "blueprint-rollback");
        var gated = await entryGate.GateStoredAsync(gate, snapshot?.ContentSnapshotJson, cancellationToken);
        return new InstallationChange(installation, version, gated, gate);
    }

    private sealed record InstallationChange(
        BlueprintInstallation Installation,
        string Version,
        BlueprintGatedContent Gated,
        BlueprintGateRequest Gate);

    private sealed record CarriedBindings(
        IReadOnlyList<BlueprintInputDefinition> Definitions,
        Dictionary<string, object?> Bindings,
        IReadOnlyList<string> Missing,
        IReadOnlyList<string> Dropped);

    private async Task<CarriedBindings> CarryRollbackBindingsAsync(
        InstallationChange change, Guid homeId, IReadOnlyDictionary<string, object?>? supplied,
        CancellationToken cancellationToken)
    {
        var blueprintId = change.Installation.BlueprintId;
        try
        {
            var inputs = await CarryBindingsAsync(change, homeId, supplied, cancellationToken);
            if (inputs.Missing.Count > 0)
                throw InputsRequired(change, inputs.Missing, $"no value for {string.Join(", ", inputs.Missing)}");

            if (homeId == Guid.Empty)
                BlueprintBindings.EnsureSchemaValid(blueprintId, inputs.Definitions, inputs.Bindings);

            return inputs;
        }
        catch (BlueprintInputBindingValidationException ex)
        {
            throw InputsRequired(
                change,
                ex.Errors.Select(e => e.InputName).Distinct().ToList(),
                string.Join("; ", ex.Errors.Select(e => $"{e.InputName}: {e.ErrorCode}")));
        }
    }

    private static BlueprintRollbackInputsRequiredException InputsRequired(
        InstallationChange change, IReadOnlyList<string> inputNames, string reason) =>
        new(change.Installation.BlueprintId, change.Version, inputNames, reason,
            BlueprintMarketplaceService.BuildInputsSchemaJson(change.Installation.BlueprintId, change.Gated.ContentJson, inputNames));

    private async Task<CarriedBindings> CarryBindingsAsync(
        InstallationChange change, Guid homeId, IReadOnlyDictionary<string, object?>? supplied,
        CancellationToken cancellationToken)
    {
        var installation = change.Installation;
        var definitions = BlueprintBindings.ParseInputDefinitions(installation.BlueprintId, change.Gated.ContentJson);
        var existing = BlueprintBindings.ReadStored(installation.InputBindingsJson);
        foreach (var (name, value) in BlueprintBindings.Copy(supplied))
            existing[name] = value;

        var missing = definitions
            .Where(d => d.Required && d.Default == null && !existing.ContainsKey(d.Name))
            .Select(d => d.Name)
            .ToList();
        if (missing.Count > 0)
            return new CarriedBindings(definitions, existing, missing, []);

        var (retained, dropped) = BlueprintBindings.RetainDeclared(existing, definitions);
        var bindings = BlueprintDefaultBindings.Apply(retained, definitions);

        if (definitions.Count > 0 && homeId != Guid.Empty)
            await bindingCheck.EnsureValidAsync(installation.BlueprintId, definitions, bindings, homeId, cancellationToken);

        return new CarriedBindings(definitions, bindings, missing, dropped);
    }

    private async Task<InstallationChange> LoadAsync(
        Guid userId, Guid installationId, bool approveScripts, string operation, CancellationToken cancellationToken)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var entry = await entryGate.FindAsync(installation.RepositoryId, installation.BlueprintId, cancellationToken);

        var gated = await entryGate.GateAsync(userId, entry, approveScripts, operation, cancellationToken);
        return new InstallationChange(
            installation, entry.Version, gated, BlueprintEntryGate.Request(userId, entry, approveScripts, operation));
    }

    private async Task<BlueprintRerendered> RerenderAsync(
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
        await entryGate.GateResolvedAsync(change.Gate, resolvedExport.DefinitionJson, cancellationToken);

        return await installationRerender.ApplyAsync(
            new BlueprintRerender(
                change.Gate.UserId, change.Installation, change.Version, resolvedExport, discardDraft,
                change.Gated.ContentJson, bindings),
            cancellationToken);
    }
}
