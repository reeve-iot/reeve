namespace Reeve.Application.Generations;

public static class UnflowedStart
{
    public static T Run<T>(Func<T> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (ExecutionContext.IsFlowSuppressed())
        {
            return start();
        }

        using var flow = ExecutionContext.SuppressFlow();
        return start();
    }
}
