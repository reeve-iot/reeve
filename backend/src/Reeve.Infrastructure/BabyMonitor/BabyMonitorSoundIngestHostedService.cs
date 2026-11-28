using Microsoft.Extensions.Hosting;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorSoundIngestHostedService(IDeviceEventFeed feed, BabyMonitorSoundIngest ingest) : IHostedService
{
    private readonly Func<DeviceEventSnapshot, CancellationToken, Task> _handler = ingest.OnEventAsync;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        feed.Subscribe(_handler);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        feed.Unsubscribe(_handler);
        return Task.CompletedTask;
    }
}
