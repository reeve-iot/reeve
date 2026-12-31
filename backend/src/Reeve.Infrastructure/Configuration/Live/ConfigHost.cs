using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed class ConfigHost(
    IEnumerable<IConfigSnapshot> snapshots,
    IClusterBus bus,
    TimeProvider time) : BackgroundService, IHostedLifecycleService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    public Task StartingAsync(CancellationToken cancellationToken) => ReloadAsync(snapshots, cancellationToken);

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var messages = bus.Subscribe<string>(
            ClusterChannels.ConfigurationChanged,
            (name, ct) => ReloadAsync(snapshots.Where(snapshot => snapshot.Group.ToString() == name), ct),
            ct => ReloadAsync(snapshots, ct));
        await Task.WhenAll(snapshots.Select(snapshot => FollowAsync(snapshot, stoppingToken))).ConfigureAwait(false);
    }

    private static async Task ReloadAsync(IEnumerable<IConfigSnapshot> snapshots, CancellationToken cancellationToken) =>
        await Task.WhenAll(snapshots.Select(snapshot => snapshot.ReloadAsync(cancellationToken)))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task FollowAsync(IConfigSnapshot snapshot, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RetryInterval, time);
        while (true)
        {
            await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Status.FailedLoads > 0)
            {
                await ReloadAsync([snapshot], cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
