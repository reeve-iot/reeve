using Reeve.Infrastructure.Plugins.Pools.Pooled;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginActionBlock
{
    public static string? RefusalOf(IWorkflowBlockFactory factory)
    {
        var refusals = RefusalsOf(factory);
        return refusals.Count == 0
            ? null
            : $"it {string.Join("; it ", refusals)}. A plugin contributes action blocks only, with input and output "
              + "ports, dynamic ones only in a native plugin, and one execution from inputs to outputs; control flow is built into the host.";
    }

    public static IReadOnlyList<string> RefusalsOf(IWorkflowBlockFactory factory)
    {
        var refusals = new List<string>();

        if (factory.SubCanvasNames.Count > 0)
            refusals.Add($"declares sub-canvases ({string.Join(", ", factory.SubCanvasNames)})");
        if (factory.OnlyDrivesItsSubCanvases)
            refusals.Add("declares itself a sub-canvas container (OnlyDrivesItsSubCanvases)");
        if (factory.SupportsDeclaredOutputs || factory.DeclaredOutputsCollect)
            refusals.Add("lets a node declare its own outputs (SupportsDeclaredOutputs, DeclaredOutputsCollect)");
        if (factory.HasDynamicPorts && factory is not PooledWorkflowBlockFactory)
            refusals.Add("declares dynamic ports (HasDynamicPorts), which only a block of a native plugin may");
        if (factory.PortsAreResolvedElsewhere)
            refusals.Add("has ports resolved elsewhere (PortsAreResolvedElsewhere)");
        if (!string.IsNullOrEmpty(factory.RunsWorkflowFrom))
            refusals.Add($"runs another workflow (RunsWorkflowFrom '{factory.RunsWorkflowFrom}')");
        if (factory.CanSuspend)
            refusals.Add("may suspend the run (CanSuspend)");
        if (factory.TypeParameters.Count > 0)
            refusals.Add($"declares generic ports (TypeParameters {string.Join(", ", factory.TypeParameters.Select(p => p.Name))})");

        foreach (var port in factory.Inputs.Concat(factory.Outputs))
        {
            if (HoldsExpression(port.Type))
                refusals.Add($"declares port '{port.Name}' of expression type {port.Type}");
            else if (port.ScopeVariables.Count > 0)
                refusals.Add($"declares expression scope variables on port '{port.Name}'");
        }

        return refusals;
    }

    private static bool HoldsExpression(PortValueType type) =>
        type.IsExpression || HoldsExpression(PortTerm.Parse(type.Name, PortTermGrammar.Declaration));

    private static bool HoldsExpression(PortTerm term) =>
        (term.Kind == PortTermKind.Constructor && string.Equals(term.Name, "Expression", StringComparison.Ordinal))
        || term.Arguments.Any(HoldsExpression);
}
