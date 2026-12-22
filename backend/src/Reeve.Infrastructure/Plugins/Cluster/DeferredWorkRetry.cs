namespace Reeve.Infrastructure.Plugins.Cluster;

internal static class DeferredWorkRetry
{
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(15);

    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    public static async Task RunAsync(Func<int, Task<bool>> walk, TimeProvider time, CancellationToken interrupted)
    {
        for (var attempt = 0; await walk(attempt).ConfigureAwait(false); attempt++)
            await Task.Delay(DelayAfter(attempt), time, interrupted).ConfigureAwait(false);
    }

    internal static TimeSpan DelayAfter(int attempt)
    {
        var delay = FirstDelay;
        for (var i = 0; i < attempt && delay < MaxDelay; i++)
            delay *= 2;
        return delay < MaxDelay ? delay : MaxDelay;
    }
}
