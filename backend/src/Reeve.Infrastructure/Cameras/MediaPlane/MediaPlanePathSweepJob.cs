using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlanePathSweepJob(
    IServiceScopeFactory scopeFactory,
    ILogger<MediaPlanePathSweepJob> logger,
    IClusterGenerations generations,
    TimeProvider time) : IOwnedJob
{
    public const string Key = "media-plane-path-sweep";

    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var (again, changed) = await RunSweepTickAsync(context, stop).ConfigureAwait(false);

        try
        {
            while (!stop.IsCancellationRequested)
            {
                await WaitAsync(again ? RetryInterval : SweepInterval, changed, stop).ConfigureAwait(false);
                (again, changed) = await RunSweepTickAsync(context, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task<(bool Again, CancellationToken Changed)> RunSweepTickAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        var changed = generations.Current?.Superseded(MediaPlaneReconciler.Type) ?? CancellationToken.None;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var sweep = scope.ServiceProvider.GetRequiredService<IMediaPlanePathSweep>();
            context.EnsureOwner();
            return ((await sweep.SweepAsync(cancellationToken).ConfigureAwait(false)).Pending, changed);
        }
        catch (Exception failure) when (failure is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(failure, "The media-plane path sweep failed; it will run again shortly.");
            return (true, changed);
        }
    }

    private async Task WaitAsync(TimeSpan interval, CancellationToken changed, CancellationToken stop)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, changed);
        try
        {
            await Task.Delay(interval, time, either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
        }
    }
}
