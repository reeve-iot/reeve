using Microsoft.Extensions.Hosting;

namespace Reeve.PluginHost;

internal sealed class PoolSiloHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
