using Orleans.Runtime;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowDebugMark
{
    private const string Key = "reeve.workflow.debug";

    public static void Set() => RequestContext.Set(Key, true);

    public static bool Read() => RequestContext.Get(Key) is true;

    public static void Remove() => RequestContext.Remove(Key);
}
