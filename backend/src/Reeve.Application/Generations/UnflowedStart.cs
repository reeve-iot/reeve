namespace Reeve.Application.Generations;

public static class UnflowedStart
{
    public static Task Run(Func<Task> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(start);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(start);
    }

    public static Task<T> Run<T>(Func<Task<T>> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(start);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(start);
    }
}
