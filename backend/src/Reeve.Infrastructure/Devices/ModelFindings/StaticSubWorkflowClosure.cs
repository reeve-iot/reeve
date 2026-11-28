using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class StaticSubWorkflowClosure
{
    public const int MaxDepth = WorkflowRunAdmission.MaxWorkflowCallDepth;

    public static IReadOnlyList<Guid> TargetsOf(WorkflowInputTrace trace) =>
        trace.Calls.Select(call => call.WorkflowId).Distinct().ToList();

    public static IReadOnlyList<Guid> Of(Guid root, Func<Guid, IEnumerable<Guid>> targetsOf)
    {
        var closure = new List<Guid> { root };
        var seen = new HashSet<Guid> { root };
        var frontier = new List<Guid> { root };

        for (var depth = 1; depth <= MaxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<Guid>();
            foreach (var parent in frontier)
            {
                foreach (var target in targetsOf(parent))
                {
                    if (seen.Add(target))
                    {
                        closure.Add(target);
                        next.Add(target);
                    }
                }
            }

            frontier = next;
        }

        return closure;
    }
}
