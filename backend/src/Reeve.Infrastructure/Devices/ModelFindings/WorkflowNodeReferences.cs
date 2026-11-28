namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class WorkflowNodeReferences
{
    private const char PathMark = '#';

    public static string For(WorkflowNodeRef node, params string[] tail)
    {
        var reference = ReferenceText.Compose(["node", node.NodeId, .. tail]);
        if (node.Canvas.IsRoot) return reference;
        var path = string.Join('/', node.Canvas.Segments.Select(step =>
            $"{ReferenceText.Escape(step.NodeId)}>{ReferenceText.Escape(step.BranchName)}"));
        return $"{reference}{PathMark}{path}";
    }
}
