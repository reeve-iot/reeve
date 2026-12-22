using Microsoft.Extensions.Hosting;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Cluster.Units;

public sealed class AppliedSnapshotCapabilityAdvertiser(IClusterCapabilities capabilities) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) =>
        capabilities.SetAsync([AppliedSnapshotCapability.Name], cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
