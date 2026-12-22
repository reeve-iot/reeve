using Reeve.Api.ClusterHost;
using Reeve.Api.Configuration;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Api.Registration.Boot;

internal static class WatchdogBoot
{
    public static void Start(
        IHostApplicationLifetime lifetime, IConfiguration configuration, StartupWatchdog startupWatchdog, BootstrapOptions options)
    {
        if (!options.WatchdogEnabled)
        {
            return;
        }

        startupWatchdog.Start(TimeSpan.FromSeconds(options.MaxStartupSeconds), async () =>
        {
            if (lifetime.ApplicationStarted.IsCancellationRequested)
            {
                return;
            }

            Console.Error.WriteLine(
                $"[safe-mode] Watchdog: ApplicationStarted not reached within {options.MaxStartupSeconds}s; exiting 75.");
            try
            {
                var failures = await SafeModeBootstrap.RecordBootFailureAsync(
                    configuration, $"Watchdog timeout after {options.MaxStartupSeconds}s.");
                Console.Error.WriteLine(failures is { } recorded
                    ? $"[safe-mode] Boot failure {recorded} recorded for this replica."
                    : "[safe-mode] Boot failure not counted toward safe mode.");
            }
            catch (Exception persistEx)
            {
                Console.Error.WriteLine($"[safe-mode] Failed to persist boot-failure state: {persistEx.Message}");
            }
            Environment.Exit(75);
        });
    }
}
