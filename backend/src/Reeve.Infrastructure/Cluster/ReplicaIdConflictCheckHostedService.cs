using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaIdConflictCheckHostedService(
    IReplicaIdConflictReporter reporter,
    IOptions<CoordinationOptions> options,
    TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Clustered != true)
            return;

        try
        {
            using var timer = new PeriodicTimer(options.Value.HeartbeatInterval, time);
            do
            {
                await reporter.CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (options.Value.Clustered != true)
            return;

        try
        {
            await reporter.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
