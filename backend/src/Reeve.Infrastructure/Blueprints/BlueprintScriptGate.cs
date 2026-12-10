using System.Text.Json;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed record BlueprintGatedContent(
    string ContentJson, WorkflowExportDto Export, bool HasCSharp, IReadOnlyCollection<string> ScriptNodeIds);

internal readonly record struct BlueprintGateRequest(
    Guid UserId, string BlueprintId, BlueprintTrustLevel TrustLevel, bool ApproveScripts, string Operation);

internal sealed class BlueprintScriptGate(
    IAuthorizationService authorization,
    IAuditWriter audit,
    IDeploymentCapabilities capabilities,
    WorkflowBlockRegistry blocks)
{
    public async Task<BlueprintGatedContent> GateContentAsync(
        BlueprintGateRequest request, int maxContentBytes, bool isTampered, string? contentJson,
        CancellationToken cancellationToken)
    {
        var blueprintId = request.BlueprintId;
        if (isTampered || contentJson is null)
            throw new BlueprintTamperedOrUnavailableException(blueprintId);

        if (contentJson.Length > maxContentBytes)
            throw new InvalidBlueprintManifestException($"blueprint '{blueprintId}' content exceeds the 2 MiB size limit");

        WorkflowExportDto? exportDto;
        try
        {
            exportDto = BlueprintContentExport.Read(contentJson, blueprintId);
        }
        catch (Exception ex) when (ex is not BlueprintContentMemberUnknownException)
        {
            throw new BlueprintTamperedOrUnavailableException(blueprintId);
        }

        if (exportDto == null)
            throw new BlueprintTamperedOrUnavailableException(blueprintId);

        var scriptNodeIds = await GateScriptsAsync(request, exportDto.DefinitionJson, cancellationToken);

        return new BlueprintGatedContent(contentJson, exportDto, scriptNodeIds.Count > 0, scriptNodeIds);
    }

    public async Task<IReadOnlyCollection<string>> GateScriptsAsync(
        BlueprintGateRequest request, string? definitionJson, CancellationToken cancellationToken)
    {
        var blueprintId = request.BlueprintId;
        if (!BlueprintGatedNodes.TryFind(definitionJson, blocks, out var gatedNodes))
            throw new InvalidBlueprintManifestException($"blueprint '{blueprintId}' holds a workflow definition that cannot be decoded");
        if (gatedNodes.Count == 0)
            return [];

        var permissions = await authorization.GetPermissionCodesAsync(request.UserId, cancellationToken);
        if (!permissions.Contains(PermissionCodes.WorkflowsScripting, StringComparer.OrdinalIgnoreCase))
        {
            await audit.WriteAsync(new AuditEntry(
                ActorUserId: request.UserId,
                Action: "workflow.scripting.denied",
                EntityType: "Blueprint",
                EntityId: null,
                Metadata: new { Reason = request.Operation, BlueprintId = blueprintId }), cancellationToken);
            throw new WorkflowScriptingPermissionException();
        }

        if (!capabilities.IsOn(CapabilitySwitches.CSharpScripting)
            && gatedNodes.Any(node => WorkflowScriptingSwitch.IsScriptBlockId(node.BlockTypeId)))
            throw WorkflowScriptingSwitch.Refusal($"Blueprint '{blueprintId}' holds a C# script block and cannot be applied.");

        var nodeIds = gatedNodes.Select(node => node.NodeId).ToList();
        if (request.TrustLevel == BlueprintTrustLevel.Community && !request.ApproveScripts)
            throw new BlueprintCSharpScriptApprovalRequiredException(nodeIds);

        return nodeIds;
    }

    public (bool HasCSharp, IReadOnlyCollection<string> NodeIds) DetectScriptNodes(string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            var root = doc.RootElement;
            var definition = root.ValueKind == JsonValueKind.Object
                ? BlueprintGatedNodes.EveryCasing(root, "definitionJson").LastOrDefault()
                : default;
            var definitionJson = definition.ValueKind switch
            {
                JsonValueKind.String => definition.GetString(),
                JsonValueKind.Undefined => contentJson,
                _ => definition.GetRawText(),
            };
            if (!BlueprintGatedNodes.TryFind(definitionJson, blocks, out var gatedNodes))
                return (false, []);
            return (gatedNodes.Count > 0, gatedNodes.Select(node => node.NodeId).ToList());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException && !DatabaseContention.IsDatabaseFault(ex))
        {
            return (false, []);
        }
    }
}
