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
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private volatile TaskCompletionSource changed = NewSignal();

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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await changed.Task.WaitAsync(Interval, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            changed = NewSignal();
            try
            {
                await types.RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The installed plugin types could not be read; this replica keeps the types it has and reads them again within {Interval}.", Interval);
            }
        }
    }

    private void OnChanged() => changed.TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
