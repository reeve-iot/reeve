using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginActionBlock
{
    public static BlockShape Read(IWorkflowBlockFactory factory, IWorkflowTypeRegistry typeRegistry)
    {
        var refusals = RefusalsOf(factory);
        if (refusals.Count > 0)
        {
            throw new InvalidOperationException(
                $"Plugin block '{factory.BlockTypeId}' is not an action block: it {string.Join("; it ", refusals)}. "
                + "A plugin contributes action blocks only, with fixed input and output ports and one execution from inputs to outputs; "
                + "control flow is built into the host.");
        }

        return BlockShape.FromPlugin(factory, typeRegistry);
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
        if (factory.HasDynamicPorts)
            refusals.Add("declares dynamic ports (HasDynamicPorts)");
        if (factory.PortsAreResolvedElsewhere)
            refusals.Add("has ports resolved elsewhere (PortsAreResolvedElsewhere)");
        if (factory.RunsWorkflowFrom is not null)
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
        type.IsExpression || ((type.IsCollection || type.IsMap) && HoldsExpression(type.ElementType));
}
