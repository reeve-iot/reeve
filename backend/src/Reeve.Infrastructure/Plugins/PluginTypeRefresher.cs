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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var changed = new SemaphoreSlim(0, 1);
        void OnChanged()
        {
            try
            {
                changed.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        config.Changed += OnChanged;
        try
        {
            while (true)
            {
                using var due = new CancellationTokenSource(Interval, clock);
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, due.Token);
                try
                {
                    await changed.WaitAsync(wake.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                }

                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            config.Changed -= OnChanged;
        }
    }

    private async Task RefreshAsync(CancellationToken stoppingToken)
    {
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
