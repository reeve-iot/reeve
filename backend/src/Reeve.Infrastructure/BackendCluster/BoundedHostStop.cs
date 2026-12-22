using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

/// <summary>
/// Stops a silo's host and gives up on it. Orleans keeps trying to write its status for minutes when the database is gone,
/// whatever token it was given, and the process ends after this stop anyway.
/// </summary>
internal static class BoundedHostStop
{
    public static async Task<bool> StopAsync(IHost host, TimeSpan budget, TimeSpan grace, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(budget);
        var stop = host.StopAsync(ending.Token);
        await Task.WhenAny(stop, Task.Delay(Timeout.InfiniteTimeSpan, ending.Token)).ConfigureAwait(false);
        if (await Task.WhenAny(stop, Task.Delay(grace, CancellationToken.None)).ConfigureAwait(false) != stop)
        {
            _ = stop.ContinueWith(static late => late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return false;
        }

        await stop.ConfigureAwait(false);
        return true;
    }
}
