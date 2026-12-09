using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class SubWorkflowArgumentReferences
{
    public static bool PassesLiterals(WorkflowVersionView caller) =>
        caller.Trace.Calls.Any(call => call.LiteralArguments.Count > 0 || call.PropertyArguments.Count > 0);

    public static IReadOnlySet<Guid> DevicesOf(IEnumerable<WorkflowVersionView?> views) =>
        views.OfType<WorkflowVersionView>().SelectMany(view => view.Devices()).ToHashSet();

    public static IReadOnlyList<DeviceReference> Read(WorkflowVersionView caller, Func<Guid, WorkflowVersionView?> viewOf,
        IReadOnlyDictionary<Guid, string> deviceTypes)
    {
        var references = new WalkedReferences("workflow", caller.WorkflowId, id => deviceTypes.GetValueOrDefault(id));

        foreach (var call in caller.Trace.Calls)
        {
            string Name(string parameter, string? key) =>
                key is null ? WorkflowNodeReferences.For(call.Node, "input", parameter) : WorkflowNodeReferences.For(call.Node, "input", parameter, key);

            var writing = new HashSet<string>(StringComparer.Ordinal);
            if ((call.LiteralArguments.Count > 0 || call.PropertyArguments.Count > 0) && viewOf(call.WorkflowId) is { } child)
            {
                var arguments = call.LiteralArguments.ToDictionary(pair => pair.Key, pair => new SuppliedValue(pair.Value, pair.Key), StringComparer.Ordinal);
                foreach (var (name, target) in call.PropertyArguments)
                    arguments[name] = SuppliedValue.Of(target, name);
                WorkflowInputWalk.Run(child, 1, arguments, viewOf, use =>
                {
                    references.Add(use, Name);
                    if (use.IsWrite) writing.UnionWith(use.OwnParams);
                });
            }

            foreach (var (name, target) in call.PropertyArguments)
                references.PutTarget(key => Name(name, key), target, writing.Contains(name));
        }

        return references.Result();
    }
}
