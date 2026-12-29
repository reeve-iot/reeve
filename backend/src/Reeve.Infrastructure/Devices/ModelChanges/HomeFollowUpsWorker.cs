using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Household.Reconciling;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed partial class HomeFollowUpsWorker(
    HomeConfigProvider home,
    DeviceFollowUpsRequest followUps,
    TimeProvider time,
    ILogger<HomeFollowUpsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = home.Changed;
            try
            {
                await followUps.AskAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (exception is not ConfigWorkUnfinishedException)
                {
                    LogNotAsked(logger, exception);
                }

                await Task.Delay(RetryAfter, time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            await changed.WaitAsync(stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The device follow-ups could not be asked to run after a change of the home; it is tried again.")]
    private static partial void LogNotAsked(ILogger logger, Exception exception);
}
