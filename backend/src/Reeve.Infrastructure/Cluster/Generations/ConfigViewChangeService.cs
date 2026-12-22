using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

internal sealed partial class ConfigViewChangeService(
    IClusterGenerations generations,
    IEnumerable<IGenerationView> views,
    TimeProvider time,
    ILogger<ConfigViewChangeService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IGenerationView[] views = [.. views];

    internal void Compare()
    {
        if (generations.Current is not { } generation) return;
        foreach (var view in views)
        {
            try
            {
                view.Observe(generation);
            }
            catch (Exception exception)
            {
                LogSubscriberFailed(logger, exception);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                Compare();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A subscriber to a configuration change failed.")]
    private static partial void LogSubscriberFailed(ILogger logger, Exception exception);
}
