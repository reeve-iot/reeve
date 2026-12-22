using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginTypeRefresher(
    IPluginTypeView types,
    IConfigView<PluginConfig> config,
    TimeProvider clock,
    ILogger<PluginTypeRefresher> logger) : BackgroundService
{
    internal static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

    private TaskCompletionSource changed = NewSignal();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        config.Changed += OnChanged;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        config.Changed -= OnChanged;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var next = Volatile.Read(ref changed).Task;
            var pause = Pauses[Math.Min(failures++, Pauses.Length - 1)];
            var settled = await TryRefreshAsync(pause, stoppingToken).ConfigureAwait(false);
            try
            {
                await next.WaitAsync(settled ? Timeout.InfiniteTimeSpan : pause, clock, stoppingToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private async Task<bool> TryRefreshAsync(TimeSpan pause, CancellationToken stoppingToken)
    {
        try
        {
            await types.RefreshAsync(stoppingToken).ConfigureAwait(false);
            return !types.Unfinished;
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The installed plugin types could not be read; this replica keeps the types it has and reads them again in {Pause}.", pause);
            return false;
        }
    }

    private void OnChanged() => Interlocked.Exchange(ref changed, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
