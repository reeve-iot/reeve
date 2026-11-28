using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.Cluster;

internal sealed class RedisClusterBusLifetime(RedisClusterBus bus) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        bus.Dispose();
        return Task.CompletedTask;
    }
}
