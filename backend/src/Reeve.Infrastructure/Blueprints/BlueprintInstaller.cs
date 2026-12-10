using System.Text.Json;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintInstaller(
    BlueprintEntryGate entryGate,
    BlueprintBindingCheck bindingCheck,
    BlueprintInstallationImport import,
    WorkflowDraftPublisher draftPublisher,
    IAuditWriter auditWriter)
{
    public const string InstallationAuditEntity = "BlueprintInstallation";

    public async Task<InstallBlueprintResponse> InstallAsync(
        Guid userId, Guid homeId, Guid repoId, string blueprintId,
        InstallBlueprintWithInputsRequest request, bool approveScripts,
        CancellationToken cancellationToken)
    {
        var entry = await entryGate.FindAsync(repoId, blueprintId, cancellationToken);
        var approved = approveScripts || request.ApproveScripts;

        var gated = await entryGate.GateAsync(userId, entry, approved, "blueprint-install", cancellationToken);

        var inputDefinitions = BlueprintBindings.ParseInputDefinitions(blueprintId, gated.ContentJson);

        var bindings = BlueprintDefaultBindings.Apply(request.InputBindings, inputDefinitions);
        if (inputDefinitions.Count > 0 && homeId != Guid.Empty)
            await bindingCheck.EnsureValidAsync(blueprintId, inputDefinitions, bindings, homeId, cancellationToken);
        else if (inputDefinitions.Count > 0)
            BlueprintBindings.EnsureSchemaValid(blueprintId, inputDefinitions, bindings);

        var resolvedJson = BlueprintBindings.Resolve(gated.Export, inputDefinitions, bindings);

        var scriptNodeIds = await entryGate.GateResolvedAsync(
            userId, entry, resolvedJson, approved, "blueprint-install", cancellationToken);
        var hasCSharp = scriptNodeIds.Count > 0;

        var exportDto = gated.Export;
        var resolvedExport = exportDto with
        {
            Name = string.IsNullOrWhiteSpace(request.NewName) ? exportDto.Name : request.NewName,
            DefinitionJson = resolvedJson,
        };

        var (identityDeviceMapping, identityRoomMapping) = BlueprintBindings.BuildLocalReferenceMappings(inputDefinitions, bindings);

        var importRequest = new WorkflowImportRequest(
            resolvedExport,
            resolvedExport.Name,
            request.FolderId,
            DeviceIdMapping: identityDeviceMapping,
            RoomIdMapping: identityRoomMapping);

        var manifestEntry = await entryGate.ReadManifestAsync(entry, cancellationToken);

        var inputBindingsJson = JsonSerializer.Serialize(bindings);

        var imported = await import.ImportAsync(
            userId, importRequest, repoId, blueprintId, manifestEntry?.Version ?? entry.Version, inputBindingsJson, cancellationToken);
        var workflow = imported.Workflow;
        var installation = imported.Installation;

        var published = (await draftPublisher.PublishAsync(userId, [workflow.Id]))[0];

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.created", InstallationAuditEntity, installation.Id,
                new { blueprintId, repoId, version = installation.InstalledVersion }),
            CancellationToken.None);
        return new InstallBlueprintResponse(workflow.Id, workflow.Name, hasCSharp, scriptNodeIds,
            published.Outcome, published.VersionId, published.VersionNumber, published.Diagnostics)
        {
            DroppedSecrets = imported.DroppedSecrets,
        };
    }
}
