namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal static class LeaseCleanup
{
    public static async ValueTask RunAllAsync(params Func<ValueTask>[] steps)
    {
        var failures = new List<Exception>();
        foreach (var step in steps)
        {
            try
            {
                await step();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }
}
