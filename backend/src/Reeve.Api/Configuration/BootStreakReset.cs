using Microsoft.AspNetCore.SignalR;
using Reeve.Api.ClusterHost;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;

namespace Reeve.Api.Configuration;

internal sealed partial class BootStreakReset(
    IConfiguration configuration,
    StartupWatchdog watchdog,
    IHubContext<AdminUpdatesHub> recoveryHub,
    ILogger<BootStreakReset> logger,
    int failuresAtStartup) : IHostedLifecycleService
{
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        watchdog.Stop();
        try
        {
            if (await SafeModeBootstrap.RecordSuccessfulBootAsync(configuration))
            {
                LogCounterReset(logger, failuresAtStartup);
            }
            else
            {
                logger.LogWarning(
                    "ApplicationStarted reached, but the database did not take the boot-state reset; this replica's stored streak still stands.");
            }

            _ = AdminRealtime.NotifyRecoveryStatusChangedAsync(recoveryHub, CancellationToken.None).ContinueWith(
                notify => logger.LogWarning(notify.Exception, "Could not announce the recovery status after start-up."),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reset boot-state counter on ApplicationStarted.");
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "ApplicationStarted reached. This replica's boot-state counter reset (was {Was}).")]
    private static partial void LogCounterReset(ILogger logger, int was);
}
