using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record WorkflowVersionView(Guid WorkflowId, WorkflowDefinition Definition, WorkflowInputTrace Trace)
{
    public static WorkflowVersionView? Read(Guid workflowId, string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return null;
        try
        {
            var definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions);
            return definition is null ? null : new WorkflowVersionView(workflowId, definition, WorkflowInputTracer.Trace(definition));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public IReadOnlySet<Guid> Devices()
    {
        var devices = new HashSet<Guid>();
        Collect(Definition, devices);
        foreach (var text in Trace.Calls.SelectMany(call => call.LiteralArguments.Values))
            if (Guid.TryParse(text, out var id))
                devices.Add(id);
        devices.UnionWith(Trace.Calls.SelectMany(call => call.PropertyArguments.Values).Select(target => target.DeviceId));
        return devices;
    }

    private static void Collect(WorkflowDefinition canvas, HashSet<Guid> devices)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null)
                continue;
            CollectNodeDevice(node, canvas, devices);
            foreach (var sub in (node.SubCanvases ?? []).Values)
                if (sub is not null)
                    Collect(sub, devices);
        }
    }

    private static void CollectNodeDevice(WorkflowNodeDefinition node, WorkflowDefinition canvas, HashSet<Guid> devices)
    {
        if (ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out var target) && target.IsTarget)
        {
            if (PropertyLiterals.TryReadTarget(node, canvas, target.DevicePort, out var literal))
                devices.Add(literal.DeviceId);
        }
        else if ((ScannedWorkflowBlocks.TryGet(node.BlockTypeId, out var scanned) ? scanned.DevicePort
            : ScannedWorkflowBlocks.TryGetDeviceOnly(node.BlockTypeId, out var cameraPort) ? cameraPort : null) is { } port
            && node.Config is { } config && config.TryGetValue(port, out var value)
            && value.ValueKind == JsonValueKind.String && Guid.TryParse(StoredJsonString.Read(value), out var id))
            devices.Add(id);
    }
}
