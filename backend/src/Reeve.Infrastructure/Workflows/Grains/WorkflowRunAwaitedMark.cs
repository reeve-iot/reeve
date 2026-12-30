using Orleans.Runtime;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowRunAwaitedMark
{
    private const string Key = "reeve.workflow.awaited";

    public static void Set(bool runOnItsWay) => RequestContext.Set(Key, runOnItsWay);

    public static bool? Take()
    {
        var runOnItsWay = RequestContext.Get(Key) as bool?;
        Remove();
        return runOnItsWay;
    }

    public static void Remove() => RequestContext.Remove(Key);
}
