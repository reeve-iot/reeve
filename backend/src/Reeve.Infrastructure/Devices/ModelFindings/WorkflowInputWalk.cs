using System.Text;
using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record SuppliedValue(string Text, string? Param, bool AsDevice = true, PropertyRef? Target = null)
{
    public static SuppliedValue Of(PropertyRef target, string? param) =>
        new(PropertyTargets.ToJson(target).GetRawText(), param, false, target);
}

internal sealed record WalkedDevice(Guid Id, string? Param);

internal sealed record WalkedKey(string Key, string? Param);

internal sealed record WalkedTarget(PropertyRef Target, string? Param);

internal sealed record BlockUse(WorkflowVersionView View, WorkflowNodeRef Node, bool IsWrite, bool DeviceOnly,
    IReadOnlyList<WalkedDevice> Devices, IReadOnlyList<WalkedKey> Keys, IReadOnlyCollection<string> OwnParams,
    IReadOnlyList<WalkedTarget> Targets);

internal static class WorkflowInputWalk
{
    public static void Run(WorkflowVersionView view, int depth, IReadOnlyDictionary<string, SuppliedValue> values,
        Func<Guid, WorkflowVersionView?> viewOf, Action<BlockUse> onBlock) =>
        new Walk(viewOf, onBlock).Visit(view, depth, values);

    private sealed class Walk(Func<Guid, WorkflowVersionView?> viewOf, Action<BlockUse> onBlock)
    {
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private readonly Dictionary<WorkflowVersionView, string[]> relevantInputs = new(ReferenceEqualityComparer.Instance);

        private static string? ConfiguredText(WorkflowDefinition root, WorkflowNodeRef node, string port)
        {
            var canvas = root;
            foreach (var step in node.Canvas.Segments)
            {
                var container = canvas.Nodes?.FirstOrDefault(item => item is not null && item.Id == step.NodeId);
                if (container?.SubCanvases is null || !container.SubCanvases.TryGetValue(step.BranchName, out var branch) || branch is null)
                    return null;
                canvas = branch;
            }

            var target = canvas.Nodes?.FirstOrDefault(item => item is not null && item.Id == node.NodeId);
            return target?.Config is { } config && config.TryGetValue(port, out var value)
                && value.ValueKind == JsonValueKind.String && StoredJsonString.Read(value) is { Length: > 0 } text ? text : null;
        }

        public void Visit(WorkflowVersionView view, int depth, IReadOnlyDictionary<string, SuppliedValue> values)
        {
            if (!seen.Add(Signature(view, depth, values)))
                return;

            foreach (var block in view.Trace.Reaches.GroupBy(reach => reach.Node))
                Use(view, block.Key, block.ToArray(), values);

            if (depth + 1 > StaticSubWorkflowClosure.MaxDepth)
                return;

            foreach (var call in view.Trace.PassedOn.GroupBy(passed => passed.Node))
            {
                var handed = call.Where(passed => values.ContainsKey(passed.Input)).ToArray();
                if (!handed.Any(passed => values[passed.Input].Param is not null) || viewOf(call.First().WorkflowId) is not { } child)
                    continue;
                Visit(child, depth + 1, ArgumentsOf(view, call.Key, handed, values));
            }
        }

        private void Use(WorkflowVersionView view, WorkflowNodeRef node, WorkflowInputReach[] reaches, IReadOnlyDictionary<string, SuppliedValue> values)
        {
            var blockTypeId = reaches[0].BlockTypeId;
            string devicePort;
            bool isWrite;
            var deviceOnly = !ScannedWorkflowBlocks.TryGet(blockTypeId, out var scanned);
            if (deviceOnly)
            {
                if (!ScannedWorkflowBlocks.TryGetDeviceOnly(blockTypeId, out devicePort!))
                    return;
                isWrite = false;
            }
            else
            {
                devicePort = scanned.DevicePort;
                isWrite = scanned.IsWrite;
            }

            var deviceInputs = reaches.Where(reach => reach.Port is TracedPort.Device or TracedPort.DeviceOnly).Select(reach => reach.Input).Distinct().ToArray();
            var keyInputs = deviceOnly ? [] : reaches.Where(reach => reach.Port == TracedPort.Key).Select(reach => reach.Input).Distinct().ToArray();
            var targetInputs = reaches.Where(reach => reach.Port == TracedPort.Target).Select(reach => reach.Input).Distinct().ToArray();
            var own = deviceInputs.Concat(keyInputs).Concat(targetInputs).Select(input => values.GetValueOrDefault(input)?.Param).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            if (own.Count == 0)
                return;

            if (!deviceOnly && scanned.IsTarget)
            {
                var targets = targetInputs.Select(values.GetValueOrDefault).Where(value => value?.Target is not null)
                    .Select(value => new WalkedTarget(value!.Target!, value.Param)).Distinct().ToArray();
                onBlock(new BlockUse(view, node, isWrite, false, [], [], own, targets));
                return;
            }

            var devices = WalkDevices(view, node, devicePort, deviceInputs, values);
            var keys = scanned.FixedKey is { } fixedKey
                ? [new WalkedKey(fixedKey, null)]
                : WalkKeys(view, node, deviceOnly, keyInputs, values);

            onBlock(new BlockUse(view, node, isWrite, deviceOnly, devices, keys, own, []));
        }

        private static List<WalkedDevice> WalkDevices(WorkflowVersionView view, WorkflowNodeRef node, string devicePort, string[] deviceInputs,
            IReadOnlyDictionary<string, SuppliedValue> values)
        {
            var devices = new List<WalkedDevice>();
            foreach (var input in deviceInputs)
                if (values.GetValueOrDefault(input) is { AsDevice: true } device && Guid.TryParse(device.Text, out var id))
                    devices.Add(new WalkedDevice(id, device.Param));
            if (!deviceInputs.Any(values.ContainsKey) && !view.Trace.UntracedWired.Contains((node, devicePort))
                && ConfiguredText(view.Definition, node, devicePort) is { } configuredDevice
                && Guid.TryParse(configuredDevice, out var configuredId))
                devices.Add(new WalkedDevice(configuredId, null));
            return devices;
        }

        private static List<WalkedKey> WalkKeys(WorkflowVersionView view, WorkflowNodeRef node, bool deviceOnly, string[] keyInputs,
            IReadOnlyDictionary<string, SuppliedValue> values)
        {
            var keys = new List<WalkedKey>();
            foreach (var input in keyInputs)
                if (values.GetValueOrDefault(input) is { Target: null } key && !keys.Any(held => held.Key == key.Text && held.Param == key.Param))
                    keys.Add(new WalkedKey(key.Text, key.Param));
            if (!deviceOnly && keys.Count == 0 && !view.Trace.UntracedWired.Contains((node, ScannedWorkflowBlocks.KeyPort))
                && ConfiguredText(view.Definition, node, ScannedWorkflowBlocks.KeyPort) is { } configuredKey)
                keys.Add(new WalkedKey(configuredKey, null));
            return keys;
        }

        private static Dictionary<string, SuppliedValue> ArgumentsOf(WorkflowVersionView view, WorkflowNodeRef call,
            WorkflowInputPassOn[] handed, IReadOnlyDictionary<string, SuppliedValue> values)
        {
            var arguments = new Dictionary<string, SuppliedValue>(StringComparer.Ordinal);
            if (view.Trace.Calls.FirstOrDefault(item => item.Node == call) is { } found)
            {
                foreach (var (name, text) in found.LiteralArguments)
                    arguments[name] = new SuppliedValue(text, null);
                foreach (var (name, target) in found.PropertyArguments)
                    arguments[name] = SuppliedValue.Of(target, null);
            }
            foreach (var passed in handed)
                arguments[passed.ChildInput] = values[passed.Input];
            return arguments;
        }

        private string Signature(WorkflowVersionView view, int depth, IReadOnlyDictionary<string, SuppliedValue> values)
        {
            if (!relevantInputs.TryGetValue(view, out var relevant))
                relevantInputs[view] = relevant = view.Trace.Reaches.Select(reach => reach.Input)
                    .Concat(view.Trace.PassedOn.Select(passed => passed.Input)).Distinct().Order(StringComparer.Ordinal).ToArray();
            var key = new StringBuilder().Append(view.WorkflowId.ToString("N")).Append('|').Append(depth);
            foreach (var input in relevant)
            {
                if (!values.TryGetValue(input, out var value))
                    continue;
                Field(key, input);
                Field(key, value.Text);
                Field(key, value.Param is null ? "-" : "+" + value.Param);
                key.Append(value.AsDevice ? 'd' : 'n');
            }

            return key.ToString();
        }

        private static void Field(StringBuilder key, string text) => key.Append('|').Append(text.Length).Append(':').Append(text);
    }
}
