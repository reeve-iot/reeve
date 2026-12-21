using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.PluginHost.Supervision;

internal sealed partial class MembershipSweeper(IAsyncEnumerable<ClusterMembershipSnapshot> updates, ClusterMembershipSnapshot initial, Func<Task> sweep, ILogger logger)
{
    private readonly Lock gate = new();
    private SweepPhase phase = new SweepPhase.Idle();
    private Task running = Task.CompletedTask;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var previous = initial;
        try
        {
            await foreach (var current in updates.WithCancellation(cancellationToken).ConfigureAwait(true))
            {
                if (SiloDepartures.Between(previous, current))
                {
                    Request();
                }

                previous = current;
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                LogNotFollowing(logger, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotFollowing(logger, exception);
        }

        await running.ConfigureAwait(true);
    }

    private void Request()
    {
        bool startNow;
        lock (gate)
        {
            (phase, startNow) = phase.Requested();
        }

        if (startNow)
        {
            running = SweepsAsync();
        }
    }

    private async Task SweepsAsync()
    {
        var again = true;
        while (again)
        {
            await SweepQuietlyAsync().ConfigureAwait(true);
            lock (gate)
            {
                (phase, again) = phase.Finished();
            }
        }
    }

    private async Task SweepQuietlyAsync()
    {
        try
        {
            await sweep().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogSweepFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor no longer follows the membership; the backend's ensure still drives it.")]
    private static partial void LogNotFollowing(ILogger logger, Exception? exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sweep after a silo left the pool failed; the backend's next ensure starts the instances of the lost silo.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
