using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using System.Collections.Immutable;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal enum TracedPort { Device, Key, DeviceOnly, Target }

internal sealed record WorkflowNodeRef(CanvasPath Canvas, string NodeId);

internal sealed record WorkflowInputReach(string Input, WorkflowNodeRef Node, string BlockTypeId, TracedPort Port, bool IsWrite);

internal sealed record WorkflowInputPassOn(string Input, WorkflowNodeRef Node, Guid WorkflowId, string ChildInput);

internal sealed record SubWorkflowCall(WorkflowNodeRef Node, Guid WorkflowId, IReadOnlyDictionary<string, string> LiteralArguments)
{
    public IReadOnlyDictionary<string, PropertyRef> PropertyArguments { get; init; } = new Dictionary<string, PropertyRef>();
}

internal sealed record WorkflowInputTrace(
    IReadOnlyList<WorkflowInputReach> Reaches,
    IReadOnlyList<WorkflowInputPassOn> PassedOn,
    IReadOnlyList<SubWorkflowCall> Calls,
    ImmutableHashSet<(WorkflowNodeRef Node, string Port)> UntracedWired)
{
    public static readonly WorkflowInputTrace Empty = new([], [], [], ImmutableHashSet<(WorkflowNodeRef, string)>.Empty);
}

internal static class WorkflowInputTracer
{
    private const string WorkflowIdKey = "WorkflowId";

    private static readonly Dictionary<(string Block, string Branch), string[]> OverwrittenByContainer = new(new BlockBranchComparer())
    {
        [("IterateOver", "Body")] = ["Item", "Index"],
        [("ForLoop", "Body")] = ["Index", "Current"],
        [("TryCatch", "Catch")] = ["Error", "Message", "ExceptionType", "FailedBlockTypeId"],
    };

    private sealed class BlockBranchComparer : IEqualityComparer<(string Block, string Branch)>
    {
        public bool Equals((string Block, string Branch) x, (string Block, string Branch) y) =>
            string.Equals(x.Block, y.Block, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Branch, y.Branch, StringComparison.Ordinal);

        public int GetHashCode((string Block, string Branch) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Block), StringComparer.Ordinal.GetHashCode(k.Branch));
    }

    private static readonly HashSet<string> EngineOnlyConfigKeys = new(StringComparer.Ordinal)
    {
        "timeoutSeconds", "retryCount", "retryEnabled", "retryBackoffSeconds",
    };

    public static WorkflowInputTrace Trace(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return WorkflowInputTrace.Empty;
        try
        {
            var definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions);
            return definition is null ? WorkflowInputTrace.Empty : Trace(definition);
        }
        catch (JsonException)
        {
            return WorkflowInputTrace.Empty;
        }
    }

    public static WorkflowInputTrace Trace(WorkflowDefinition definition)
    {
        var reaches = new List<WorkflowInputReach>();
        var passedOn = new List<WorkflowInputPassOn>();
        var calls = new List<SubWorkflowCall>();
        var untracedWired = new HashSet<(WorkflowNodeRef, string)>();
        WalkInputs(definition, CanvasPath.Root, name => [name], new HashSet<WorkflowDefinition>(ReferenceEqualityComparer.Instance), reaches, passedOn, untracedWired);
        CollectCalls(definition, CanvasPath.Root, new HashSet<WorkflowDefinition>(ReferenceEqualityComparer.Instance), calls);
        return new WorkflowInputTrace(reaches.Distinct().ToList(), passedOn.Distinct().ToList(), calls, untracedWired.ToImmutableHashSet());
    }

    private static void WalkInputs(
        WorkflowDefinition canvas, CanvasPath at, Func<string, IReadOnlyCollection<string>> rootsOf,
        HashSet<WorkflowDefinition> path, List<WorkflowInputReach> reaches, List<WorkflowInputPassOn> passedOn, HashSet<(WorkflowNodeRef, string)> untracedWired)
    {
        if (!path.Add(canvas))
            return;

        var nodes = new Dictionary<string, WorkflowNodeDefinition>(StringComparer.Ordinal);
        foreach (var node in canvas.Nodes ?? [])
            if (node is not null) nodes.TryAdd(node.Id, node);
        var inputNodes = nodes.Values.Where(n => n.BlockTypeId == WorkflowGraphHelpers.WorkflowInputBlockTypeId).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var branchPorts = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);

        TraceInputEdges(canvas, at, rootsOf, nodes, inputNodes, branchPorts, reaches, passedOn);
        CollectUntracedWiredPorts(canvas, at, rootsOf, nodes, inputNodes, untracedWired);
        WalkBranchCanvases(at, nodes, branchPorts, path, reaches, passedOn, untracedWired);

        path.Remove(canvas);
    }

    private static void TraceInputEdges(
        WorkflowDefinition canvas, CanvasPath at, Func<string, IReadOnlyCollection<string>> rootsOf,
        Dictionary<string, WorkflowNodeDefinition> nodes, HashSet<string> inputNodes,
        Dictionary<string, Dictionary<string, HashSet<string>>> branchPorts,
        List<WorkflowInputReach> reaches, List<WorkflowInputPassOn> passedOn)
    {
        foreach (var edge in canvas.Edges ?? [])
        {
            if (edge is null || edge.Mappings is not { } mappings || !inputNodes.Contains(edge.SourceNodeId)
                || !nodes.TryGetValue(edge.TargetNodeId, out var target))
                continue;

            foreach (var wire in WorkflowGraphHelpers.ReadMappings(mappings).Where(m => !m.IsLiteral))
            {
                var roots = rootsOf(wire.SourceOutput);
                if (roots.Count == 0)
                    continue;

                foreach (var root in roots)
                    Reach(canvas, at, target, wire.TargetInput, root, reaches, passedOn);

                if (target.SubCanvases is { Count: > 0 })
                    HoldBranchPort(branchPorts, target.Id, wire.TargetInput, roots);
            }
        }
    }

    private static void HoldBranchPort(
        Dictionary<string, Dictionary<string, HashSet<string>>> branchPorts, string targetId, string targetInput, IReadOnlyCollection<string> roots)
    {
        if (!branchPorts.TryGetValue(targetId, out var ports))
            branchPorts[targetId] = ports = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!ports.TryGetValue(targetInput, out var held))
            ports[targetInput] = held = new HashSet<string>(StringComparer.Ordinal);
        held.UnionWith(roots);
    }

    private static void CollectUntracedWiredPorts(
        WorkflowDefinition canvas, CanvasPath at, Func<string, IReadOnlyCollection<string>> rootsOf,
        Dictionary<string, WorkflowNodeDefinition> nodes, HashSet<string> inputNodes, HashSet<(WorkflowNodeRef, string)> untracedWired)
    {
        var wiredPorts = new HashSet<(WorkflowNodeRef Node, string Port)>();
        var tracedPorts = new HashSet<(WorkflowNodeRef Node, string Port)>();
        foreach (var edge in canvas.Edges ?? [])
        {
            if (edge is null || edge.Mappings is not { } mappings || !nodes.TryGetValue(edge.TargetNodeId, out var target))
                continue;

            foreach (var wire in WorkflowGraphHelpers.ReadMappings(mappings))
            {
                var port = (new WorkflowNodeRef(at, target.Id), wire.TargetInput);
                wiredPorts.Add(port);
                if (inputNodes.Contains(edge.SourceNodeId) && !wire.IsLiteral && rootsOf(wire.SourceOutput).Count > 0)
                    tracedPorts.Add(port);
            }
        }

        untracedWired.UnionWith(wiredPorts.Except(tracedPorts));
    }

    private static void WalkBranchCanvases(
        CanvasPath at, Dictionary<string, WorkflowNodeDefinition> nodes,
        Dictionary<string, Dictionary<string, HashSet<string>>> branchPorts,
        HashSet<WorkflowDefinition> path, List<WorkflowInputReach> reaches, List<WorkflowInputPassOn> passedOn, HashSet<(WorkflowNodeRef, string)> untracedWired)
    {
        foreach (var (nodeId, ports) in branchPorts)
        {
            var container = nodes[nodeId];
            foreach (var (branch, sub) in container.SubCanvases!)
            {
                if (sub is null)
                    continue;
                var overwritten = OverwrittenByContainer.GetValueOrDefault((container.BlockTypeId, branch)) ?? [];
                WalkInputs(
                    sub, at.Child(nodeId, branch),
                    name => !overwritten.Contains(name) && ports.TryGetValue(name, out var roots) ? roots : [],
                    path, reaches, passedOn, untracedWired);
            }
        }
    }

    private static void Reach(
        WorkflowDefinition canvas, CanvasPath at, WorkflowNodeDefinition target, string port, string root,
        List<WorkflowInputReach> reaches, List<WorkflowInputPassOn> passedOn)
    {
        var node = new WorkflowNodeRef(at, target.Id);
        if (ScannedWorkflowBlocks.TryGet(target.BlockTypeId, out var scanned))
        {
            if (string.Equals(port, scanned.DevicePort, StringComparison.Ordinal))
                reaches.Add(new WorkflowInputReach(root, node, target.BlockTypeId, scanned.IsTarget ? TracedPort.Target : TracedPort.Device, scanned.IsWrite));
            else if (!scanned.IsTarget && string.Equals(port, ScannedWorkflowBlocks.KeyPort, StringComparison.Ordinal))
                reaches.Add(new WorkflowInputReach(root, node, target.BlockTypeId, TracedPort.Key, scanned.IsWrite));
        }
        else if (ScannedWorkflowBlocks.TryGetDeviceOnly(target.BlockTypeId, out var cameraPort))
        {
            if (string.Equals(port, cameraPort, StringComparison.Ordinal))
                reaches.Add(new WorkflowInputReach(root, node, target.BlockTypeId, TracedPort.DeviceOnly, false));
        }
        else if (StaticWorkflowId(target, canvas) is { } workflowId)
        {
            passedOn.Add(new WorkflowInputPassOn(root, node, workflowId, port));
        }
    }

    private static void CollectCalls(WorkflowDefinition canvas, CanvasPath at, HashSet<WorkflowDefinition> path, List<SubWorkflowCall> calls)
    {
        if (!path.Add(canvas))
            return;

        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null)
                continue;
            if (StaticWorkflowId(node, canvas) is { } workflowId)
                calls.Add(new SubWorkflowCall(new WorkflowNodeRef(at, node.Id), workflowId, LiteralArguments(node, canvas))
                {
                    PropertyArguments = PropertyLiterals.TargetsOf(node, canvas)
                        .Where(argument => argument.Key != WorkflowIdKey).ToDictionary(StringComparer.Ordinal),
                });
            foreach (var (branch, sub) in node.SubCanvases ?? [])
            {
                if (sub is not null)
                    CollectCalls(sub, at.Child(node.Id, branch), path, calls);
            }
        }

        path.Remove(canvas);
    }

    internal static Guid? StaticWorkflowId(WorkflowNodeDefinition node, WorkflowDefinition canvas)
    {
        if (!string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
            || node.Config is not { } config
            || !config.TryGetValue(WorkflowIdKey, out var value)
            || value.ValueKind != JsonValueKind.String
            || !Guid.TryParse(StoredJsonString.Read(value), out var id))
            return null;

        return IncomingMappings(node, canvas).Any(m => m.TargetInput == WorkflowIdKey) ? null : id;
    }

    private static Dictionary<string, string> LiteralArguments(WorkflowNodeDefinition node, WorkflowDefinition canvas)
    {
        var literals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in node.Config ?? [])
        {
            if (name != WorkflowIdKey && !name.StartsWith("__", StringComparison.Ordinal) && !EngineOnlyConfigKeys.Contains(name)
                && Literal(value) is { } text)
                literals[name] = text;
        }

        foreach (var mapping in IncomingMappings(node, canvas).Where(m => m.IsLiteral))
        {
            if (mapping.LiteralValue is string text && !IsExpression(text))
                literals[mapping.TargetInput] = text;
            else
                literals.Remove(mapping.TargetInput);
        }

        return literals;
    }

    private static string? Literal(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && StoredJsonString.Read(value) is { } text && !IsExpression(text) ? text : null;

    internal static bool IsExpression(string text) => ExpressionSource.IsExpression(text);

    internal static IEnumerable<WorkflowMappingDefinition> IncomingMappings(WorkflowNodeDefinition node, WorkflowDefinition canvas) =>
        (canvas.Edges ?? [])
            .Where(e => e is { Mappings: not null } && string.Equals(e.TargetNodeId, node.Id, StringComparison.Ordinal))
            .SelectMany(e => WorkflowGraphHelpers.ReadMappings(e.Mappings!.Value));
}
