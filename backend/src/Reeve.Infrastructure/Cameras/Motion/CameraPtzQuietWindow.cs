using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.Motion;

public interface ICameraPtzQuietWindow
{
    Task SignalAsync(Guid cameraId, CancellationToken cancellationToken);

    Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken);
}

internal sealed class CameraPtzQuietWindow : ICameraPtzQuietWindow
{
    private readonly IMotionStretchStore store;
    private readonly IOptions<CameraMotionOptions> options;
    private readonly TimeProvider time;
    private readonly RedisOutageWarning outage;

    public CameraPtzQuietWindow(
        IMotionStretchStore store,
        IOptions<CameraMotionOptions> options,
        TimeProvider time,
        ILogger<CameraPtzQuietWindow> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        this.store = store;
        this.options = options;
        this.time = time;
        outage = new RedisOutageWarning(logger, "a camera move does not mask motion until it answers.");
    }

    public Task SignalAsync(Guid cameraId, CancellationToken cancellationToken) =>
        SignalAsync(cameraId, time.GetUtcNow(), cancellationToken);

    public async Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken)
    {
        var quiet = TimeSpan.FromSeconds(options.Value.PtzQuietSeconds);
        if (quiet <= TimeSpan.Zero)
        {
            return;
        }

        var now = time.GetUtcNow();
        try
        {
            await store.RecordPtzSignalAsync(cameraId, signalAt < now ? signalAt : now, now + quiet, now, cancellationToken).ConfigureAwait(false);
            outage.Succeeded();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            outage.Failed(exception);
        }
    }
}
