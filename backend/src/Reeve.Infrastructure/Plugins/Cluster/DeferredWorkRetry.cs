namespace Reeve.Infrastructure.Plugins.Cluster;

internal static class DeferredWorkRetry
{
    public static async Task RunAsync(Func<int, Task<bool>> walk, PluginsOptions options, TimeProvider time, CancellationToken interrupted)
    {
        for (var attempt = 0; await walk(attempt).ConfigureAwait(false); attempt++)
            await Task.Delay(Grown(options.TypeCatchUpRetryDelay, options, attempt), time, interrupted).ConfigureAwait(false);
    }

    public static TimeSpan Grown(TimeSpan first, PluginsOptions options, int attempt)
    {
        var ceiling = options.TypeCatchUpRetryMaxDelay > first ? options.TypeCatchUpRetryMaxDelay : first;
        var grown = first;
        for (var i = 0; i < attempt && grown > TimeSpan.Zero && grown < ceiling; i++)
            grown *= 2;
        return grown < ceiling ? grown : ceiling;
    }
}
