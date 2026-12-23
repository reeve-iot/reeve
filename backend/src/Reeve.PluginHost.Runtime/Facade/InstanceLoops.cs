namespace Reeve.PluginHost.Facade;

internal static class InstanceLoops
{
    public static T Unflowed<T>(Func<T> start)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return start();
        }

        using var flow = ExecutionContext.SuppressFlow();
        return start();
    }

    public static Task Run(Func<Task> loop) => Unflowed(() => Task.Run(loop));
}
