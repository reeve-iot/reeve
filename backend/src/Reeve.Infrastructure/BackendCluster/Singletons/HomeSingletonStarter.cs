using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

internal sealed partial class HomeSingletonStarter(
    IEnumerable<HomeSingleton> singletons,
    IBackendCluster cluster,
    TimeProvider time,
    ILogger<HomeSingletonStarter> logger) : BackgroundService
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IGrainFactory grains;
        try
        {
            grains = cluster.Grains;
        }
        catch (WorkflowHostStartingException)
        {
            LogNoSilo(logger);
            return;
        }

        await Task.WhenAll(singletons.Select(singleton => EnsureRunningAsync(grains, singleton, stoppingToken))).ConfigureAwait(false);
    }

    private async Task EnsureRunningAsync(IGrainFactory grains, HomeSingleton singleton, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await singleton.Find(grains).EnsureRunning().WaitAsync(stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogNotRunning(logger, exception, singleton.Name, RetryDelay.TotalSeconds);
            }

            await Task.Delay(RetryDelay, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica has no silo in the backend cluster and starts no home singleton.")]
    private static partial void LogNoSilo(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The home singleton {Singleton} could not be reached and is tried again in {Seconds} s.")]
    private static partial void LogNotRunning(ILogger logger, Exception exception, string singleton, double seconds);
}
