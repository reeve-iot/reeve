using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallBroadcasterLifetime(PluginInstallBroadcaster broadcaster) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        broadcaster.Dispose();
        return Task.CompletedTask;
    }
}
