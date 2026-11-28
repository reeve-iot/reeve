using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Units;

public abstract class OwnedUnitHost(HeldUnitKinds held, TimeProvider time, ILogger logger) : IOwnedUnit
{
    internal static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim gate = new(1, 1);

    internal TimeProvider Time => time;

    internal ILogger Logger => logger;

    internal static TimeSpan NextBackoff(TimeSpan backoff) =>
        TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));

    protected abstract Task StartCoreAsync(OwnedContext context, CancellationToken stop);

    protected abstract Task StopCoreAsync();

    public async Task OnAcquiredAsync(OwnedContext context, CancellationToken stop)
    {
        var backoff = InitialBackoff;
        while (!stop.IsCancellationRequested)
        {
            if (await TryStartAsync(context, stop).ConfigureAwait(false))
            {
                break;
            }

            try
            {
                await Task.Delay(backoff, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = NextBackoff(backoff);
        }

        await WaitForStopAsync(stop).ConfigureAwait(false);
    }

    public async Task OnLostAsync(OwnedContext context)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            held.Remove(context.Kind);
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> TryStartAsync(OwnedContext context, CancellationToken stop)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (stop.IsCancellationRequested)
            {
                return true;
            }

            held.Add(context.Kind);
            await StartCoreAsync(context, stop).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "Unit {Kind} failed to start; it is retried until the tenure ends.", context.Kind);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task WaitForStopAsync(CancellationToken stop)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = stop.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), stopped);
        await stopped.Task.ConfigureAwait(false);
    }
}
