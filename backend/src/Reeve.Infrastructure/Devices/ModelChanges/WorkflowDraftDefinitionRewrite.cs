using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class WorkflowDraftDefinitionRewrite
{
    private const string CameraDevicePort = "Device";

    private static readonly HashSet<string> DeviceOnlyBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetCameraMediaUrl", "SendCameraNotification",
    };

    public static string? Rewrite(string definitionJson, IDeviceReferenceMap map, List<(string OldReference, string NewReference)>? keyChanges = null)
    {
        WorkflowDefinition? definition;
        try { definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return null; }
        return definition is not null && Visit(definition, CanvasPath.Root, map, keyChanges) ? definition.ToJson() : null;
    }

    private static bool Visit(WorkflowDefinition canvas, CanvasPath at, IDeviceReferenceMap map,
        List<(string OldReference, string NewReference)>? keyChanges)
    {
        var changed = false;
        var wired = WiredPorts(canvas);
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null) continue;
            changed |= RewriteNode(canvas, node, at, wired, map, keyChanges);
            foreach (var (branch, sub) in node.SubCanvases ?? [])
                if (sub is not null) changed |= Visit(sub, at.Child(node.Id, branch), map, keyChanges);
        }
        return changed;
    }

    private static bool RewriteNode(WorkflowDefinition canvas, WorkflowNodeDefinition node, CanvasPath at,
        Dictionary<string, HashSet<string>> wired, IDeviceReferenceMap map, List<(string OldReference, string NewReference)>? keyChanges)
    {
        var changed = false;
        var nodeAt = new WorkflowNodeRef(at, node.Id);
        if (ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out var target) && target.IsTarget)
            changed |= RewriteTarget(canvas, node, target.DevicePort, map, key => WorkflowNodeReferences.For(nodeAt, key), keyChanges);
        else if (string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase))
            foreach (var input in PropertyLiterals.TargetsOf(node, canvas).Keys)
                changed |= RewriteTarget(canvas, node, input, map, key => WorkflowNodeReferences.For(nodeAt, "input", input, key), keyChanges);
        else if (node.Config is { } config)
        {
            var ports = wired.GetValueOrDefault(node.Id) ?? [];
            if (ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out var scanned)) changed |= scanned.FixedKey is { } fixedKey
                ? RewriteFixedKeyBlock(config, ports, scanned.DevicePort, fixedKey, map)
                : RewriteBlock(config, ports, scanned.DevicePort, true, map, nodeAt, keyChanges);
            else if (DeviceOnlyBlocks.Contains(node.BlockTypeId)) changed |= RewriteBlock(config, ports, CameraDevicePort, false, map, nodeAt, keyChanges);
        }
        return changed;
    }

    private static Dictionary<string, HashSet<string>> WiredPorts(WorkflowDefinition canvas)
    {
        var wired = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var edge in canvas.Edges ?? [])
        {
            if (edge is not { Mappings: { } mappings }) continue;
            if (!wired.TryGetValue(edge.TargetNodeId, out var ports)) wired[edge.TargetNodeId] = ports = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in WorkflowGraphHelpers.ReadMappings(mappings)) ports.Add(mapping.TargetInput);
        }
        return wired;
    }

    private static bool RewriteTarget(WorkflowDefinition canvas, WorkflowNodeDefinition node, string input, IDeviceReferenceMap map,
        Func<string, string> referenceOf, List<(string OldReference, string NewReference)>? keyChanges)
    {
        if (!PropertyLiterals.TryReadTarget(node, canvas, input, out var target) || target.Key.Length == 0
            || !PropertyLiterals.TryFindLiteralEdge(node, canvas, input, out var edge)
            || map.MapDeviceKey(target.DeviceId, target.Key) is not var (newDevice, newKey))
            return false;
        if (JsonNode.Parse(edge.Mappings!.Value.GetRawText()) is not JsonObject mappings || mappings[input] is not JsonObject mapping)
            return false;
        var literalName = mapping.Select(member => member.Key).FirstOrDefault(name => name == "literalValue")
            ?? mapping.Select(member => member.Key).First(name => string.Equals(name, "literalValue", StringComparison.OrdinalIgnoreCase));
        mapping[literalName] = JsonNode.Parse(PropertyTargets.ToJson(new PropertyRef(newDevice, newKey)).GetRawText());
        edge.Mappings = JsonSerializer.SerializeToElement(mappings);
        if (newKey != target.Key) keyChanges?.Add((referenceOf(target.Key), referenceOf(newKey)));
        return true;
    }

    private static bool RewriteFixedKeyBlock(Dictionary<string, JsonElement> config, HashSet<string> wired, string devicePort,
        string fixedKey, IDeviceReferenceMap map)
    {
        if (wired.Contains(devicePort) || !config.TryGetValue(devicePort, out var element) || element.ValueKind != JsonValueKind.String
            || !Guid.TryParse(element.GetString(), out var deviceId)
            || map.MapDeviceKey(deviceId, fixedKey) is not var (newDevice, newKey) || newKey != fixedKey)
            return false;
        config[devicePort] = JsonSerializer.SerializeToElement(newDevice.ToString("D"));
        return true;
    }

    private static bool RewriteBlock(Dictionary<string, JsonElement> config, HashSet<string> wired, string devicePort, bool keyed,
        IDeviceReferenceMap map, WorkflowNodeRef node, List<(string OldReference, string NewReference)>? keyChanges)
    {
        if (wired.Contains(devicePort) || (keyed && wired.Contains(ScannedWorkflowBlocks.KeyPort))) return false;
        if (!config.TryGetValue(devicePort, out var deviceElement) || deviceElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(deviceElement.GetString(), out var deviceId)) return false;
        if (!keyed)
        {
            if (map.MapDevice(deviceId) is not { } device) return false;
            config[devicePort] = JsonSerializer.SerializeToElement(device.ToString("D"));
            return true;
        }
        if (!config.TryGetValue(ScannedWorkflowBlocks.KeyPort, out var keyElement) || keyElement.ValueKind != JsonValueKind.String
            || keyElement.GetString() is not { Length: > 0 } key) return false;
        if (map.MapDeviceKey(deviceId, key) is not var (newDevice, newKey)) return false;
        config[devicePort] = JsonSerializer.SerializeToElement(newDevice.ToString("D"));
        config[ScannedWorkflowBlocks.KeyPort] = JsonSerializer.SerializeToElement(newKey);
        if (newKey != key) keyChanges?.Add((WorkflowNodeReferences.For(node, key), WorkflowNodeReferences.For(node, newKey)));
        return true;
    }
}
