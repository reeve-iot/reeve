using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class WorkflowReferenceDefinitionReader
{
    private const string WorkflowObjectType = "workflow";

    public static IReadOnlyList<DeviceReference> Read(Guid workflowId, string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return [];
        WorkflowDefinition? definition;
        try { definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return []; }
        var result = new List<DeviceReference>();
        if (definition is not null) Visit(definition, CanvasPath.Root, workflowId, result);
        return result;
    }

    private static void Visit(WorkflowDefinition canvas, CanvasPath at, Guid workflowId, List<DeviceReference> result)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null) continue;
            if (ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out var scanned) && scanned.IsTarget)
                VisitTargetBlock(node, canvas, at, workflowId, scanned, result);
            else if (ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out scanned))
                VisitScannedBlock(node, canvas, at, workflowId, scanned, result);
            else if (string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                     && WorkflowInputTracer.StaticWorkflowId(node, canvas) is null)
                VisitSubWorkflowArguments(node, canvas, at, workflowId, result);
            else if (ScannedWorkflowBlocks.TryGetDeviceOnly(node.BlockTypeId, out var devicePort))
                VisitDeviceOnlyBlock(node, canvas, at, workflowId, devicePort, result);
            foreach (var (branch, sub) in node.SubCanvases ?? [])
                if (sub is not null) Visit(sub, at.Child(node.Id, branch), workflowId, result);
        }
    }

    private static void VisitTargetBlock(WorkflowNodeDefinition node, WorkflowDefinition canvas, CanvasPath at, Guid workflowId,
        ScannedWorkflowBlock scanned, List<DeviceReference> result)
    {
        if (PropertyLiterals.TryReadTarget(node, canvas, scanned.DevicePort, out var target))
            result.Add(TargetReference(workflowId, new WorkflowNodeRef(at, node.Id), target, scanned.IsWrite,
                scanned.IsWrite ? TargetValue(node, canvas, target.Key) : null));
    }

    private static void VisitScannedBlock(WorkflowNodeDefinition node, WorkflowDefinition canvas, CanvasPath at, Guid workflowId,
        ScannedWorkflowBlock scanned, List<DeviceReference> result)
    {
        var write = scanned.IsWrite;
        var config = node.Config;
        var devicePortMappings = WorkflowInputTracer.IncomingMappings(node, canvas).Where(m => m.TargetInput == scanned.DevicePort).ToArray();
        var keyPortMappings = WorkflowInputTracer.IncomingMappings(node, canvas).Where(m => m.TargetInput == ScannedWorkflowBlocks.KeyPort).ToArray();
        if (config is not null && devicePortMappings.Length == 0 && TryGuid(config, scanned.DevicePort, out var deviceId))
        {
            var reference = new WorkflowNodeRef(at, node.Id);
            var key = scanned.FixedKey ?? (keyPortMappings.Length == 0 ? ConfiguredKey(config) : null);
            if (key is { Length: > 0 })
                result.Add(new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(reference, key)), deviceId, key, null, null,
                    write ? DeviceReferenceKind.Write : DeviceReferenceKind.StateRead,
                    write ? LiteralValue(node, canvas, key) : null));
            else
                result.Add(new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(reference, "")), deviceId, null, null, null,
                    DeviceReferenceKind.Device));
        }
    }

    private static string? ConfiguredKey(IReadOnlyDictionary<string, JsonElement> config) =>
        config.TryGetValue(ScannedWorkflowBlocks.KeyPort, out var element) && element.ValueKind == JsonValueKind.String
            ? StoredJsonString.Read(element)
            : null;

    private static void VisitSubWorkflowArguments(WorkflowNodeDefinition node, WorkflowDefinition canvas, CanvasPath at, Guid workflowId,
        List<DeviceReference> result)
    {
        var reference = new WorkflowNodeRef(at, node.Id);
        foreach (var (input, target) in PropertyLiterals.TargetsOf(node, canvas))
            result.Add(ArgumentReference(workflowId, reference, input, target));
    }

    private static void VisitDeviceOnlyBlock(WorkflowNodeDefinition node, WorkflowDefinition canvas, CanvasPath at, Guid workflowId,
        string devicePort, List<DeviceReference> result)
    {
        var cameraDevicePortMappings = WorkflowInputTracer.IncomingMappings(node, canvas).Where(m => m.TargetInput == devicePort).ToArray();
        if (cameraDevicePortMappings.Length == 0 && node.Config is { } cameraConfig && TryGuid(cameraConfig, devicePort, out var cameraId))
            result.Add(new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(new WorkflowNodeRef(at, node.Id), "")), cameraId, null, null, null,
                DeviceReferenceKind.Device));
    }

    internal static DeviceReference TargetReference(Guid workflowId, WorkflowNodeRef node, PropertyRef target, bool write,
        DeviceCommandValue? storedValue = null) =>
        target.Key.Length == 0
            ? new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(node, "")), target.DeviceId, null, null, null,
                DeviceReferenceKind.Device)
            : new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(node, target.Key)), target.DeviceId, target.Key,
                null, null, write ? DeviceReferenceKind.Write : DeviceReferenceKind.StateRead, storedValue);

    private static DeviceReference ArgumentReference(Guid workflowId, WorkflowNodeRef node, string input, PropertyRef target) =>
        target.Key.Length == 0
            ? new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(node, "input", input)), target.DeviceId, null,
                null, null, DeviceReferenceKind.Device)
            : new DeviceReference(WorkflowObjectType, workflowId, BoundReference(WorkflowNodeReferences.For(node, "input", input, target.Key)),
                target.DeviceId, target.Key, null, null, DeviceReferenceKind.StateRead);

    private static DeviceCommandValue? TargetValue(WorkflowNodeDefinition node, WorkflowDefinition canvas, string key) =>
        PropertyLiterals.TryReadLiteral(node, canvas, ValuePort, out var literal) ? SetPropertyBlock.TryReadDomainValue(key, literal) : null;

    private static DeviceCommandValue? LiteralValue(WorkflowNodeDefinition node, WorkflowDefinition canvas, string key)
    {
        var config = node.Config;
        if (config is null || !config.TryGetValue(KindPort, out var kind)) return null;
        JsonElement value;
        if (WorkflowInputTracer.IncomingMappings(node, canvas).Any(mapping => mapping.TargetInput == ValuePort))
        {
            if (!PropertyLiterals.TryReadLiteral(node, canvas, ValuePort, out value)) return null;
        }
        else if (!config.TryGetValue(ValuePort, out value)) return null;
        return StoredDomainValue.TryRead(key, kind, value);
    }

    private const string ValuePort = "Value";
    private const string KindPort = "Kind";

    private static string BoundReference(string reference) => DeviceModelReference.Bound(reference);

    private static bool TryGuid(IReadOnlyDictionary<string, JsonElement> config, string name, out Guid value)
    {
        value = Guid.Empty;
        return config.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String
            && Guid.TryParse(StoredJsonString.Read(element), out value);
    }
}
