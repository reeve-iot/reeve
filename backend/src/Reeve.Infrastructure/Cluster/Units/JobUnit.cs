using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Units;

public sealed class JobUnit<TJob>(
    TJob job,
    HeldUnitKinds held,
    TimeProvider time,
    ILogger<JobUnit<TJob>> logger) : OwnedUnitHost(held, time, logger)
    where TJob : class, IOwnedJob
{
    private Task? running;

    protected override Task StartCoreAsync(OwnedContext context, CancellationToken stop)
    {
        running = Task.Run(() => SuperviseAsync(context, stop), CancellationToken.None);
        return Task.CompletedTask;
    }

    protected override async Task StopCoreAsync()
    {
        if (running is { } loop)
        {
            running = null;
            await loop.ConfigureAwait(false);
        }
    }

    private async Task SuperviseAsync(OwnedContext context, CancellationToken stop)
    {
        var backoff = InitialBackoff;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await job.RunAsync(context, stop).ConfigureAwait(false);
                return;
            }
            catch (OwnershipLostException)
            {
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Logger.LogError(exception, "Job {Kind} failed; it is run again until the tenure ends.", context.Kind);
            }

            try
            {
                await Task.Delay(backoff, Time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = NextBackoff(backoff);
        }
    }
}
