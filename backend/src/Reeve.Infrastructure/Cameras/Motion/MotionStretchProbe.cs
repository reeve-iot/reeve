using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class MotionStretchProbe(
    MotionStretchCloser closer,
    TimeProvider time,
    ILogger<MotionStretchProbe> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var outage = new RedisOutageWarning(logger, "open motion stretches are closed once it answers.");
        using var timer = new PeriodicTimer(MotionStretchTiming.ProbeEvery, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await closer.ProbeAsync(stoppingToken).ConfigureAwait(false);
                    outage.Succeeded();
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    outage.Failed(exception);
                }
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
