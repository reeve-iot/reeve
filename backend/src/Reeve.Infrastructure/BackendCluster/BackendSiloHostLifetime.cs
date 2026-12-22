using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSiloHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
