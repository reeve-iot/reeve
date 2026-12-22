using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.Motion;

public interface ICameraPtzQuietWindow
{
    Task SignalAsync(Guid cameraId, CancellationToken cancellationToken);

    Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken);
}

internal sealed class CameraPtzQuietWindow(
    IBackendCluster cluster,
    IOptions<CameraMotionOptions> options,
    TimeProvider time,
    ILogger<CameraPtzQuietWindow> logger) : ICameraPtzQuietWindow
{
    private readonly MotionOutageWarning outage = new(logger, "a camera move does not mask motion until it answers.");

    public Task SignalAsync(Guid cameraId, CancellationToken cancellationToken) =>
        SignalAsync(cameraId, time.GetUtcNow(), cancellationToken);

    public async Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken)
    {
        var quietFor = TimeSpan.FromSeconds(options.Value.PtzQuietSeconds);
        if (quietFor <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await cluster.Grains.GetGrain<ICameraMotionGrain>(cameraId).SignalMovedAsync(signalAt, quietFor)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            outage.Succeeded();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            outage.Failed(exception);
        }
    }
}
