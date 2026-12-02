using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal static class Awaited
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    public static async Task For(Task task, string what)
    {
        try
        {
            await task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Gave up after {HangGuard.TotalSeconds:0} seconds waiting for {what}.");
        }
    }

    public static async Task<T> For<T>(Task<T> task, string what)
    {
        await For((Task)task, what);
        return await task;
    }
}
