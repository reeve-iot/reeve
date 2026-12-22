using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeConfigReconcileLoop(
    Func<bool, CancellationToken, Task> pass,
    TimeProvider timeProvider,
    TimeSpan interval,
    ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource reconcileStop = new();
    private readonly SemaphoreSlim configWake = new(0, 1);
    private Task? reconcileLoop;

    internal void Start() => reconcileLoop = UnflowedStart.Run(() => RunAsync(reconcileStop.Token));

    internal void Wake()
    {
        try
        {
            if (configWake.CurrentCount == 0) configWake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    internal async Task StopAsync()
    {
        await reconcileStop.CancelAsync().ConfigureAwait(false);
        if (reconcileLoop is not { } loop)
        {
            return;
        }

        try { await loop.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "Matter bridge configuration reconciliation stopped with an error."); }
        finally { reconcileLoop = null; }
    }

    public void Dispose() => reconcileStop.Dispose();

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval, timeProvider);
        Task<bool>? tick = null;
        Task? wake = null;
        await pass(true, ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            tick ??= timer.WaitForNextTickAsync(ct).AsTask();
            wake ??= configWake.WaitAsync(ct);
            await Task.WhenAny(tick, wake).ConfigureAwait(false);
            var ticked = tick.IsCompleted;
            if (ticked)
            {
                await tick.ConfigureAwait(false);
                tick = null;
            }
            if (wake.IsCompleted)
            {
                await wake.ConfigureAwait(false);
                wake = null;
            }

            await pass(ticked, ct).ConfigureAwait(false);
        }
    }
}
