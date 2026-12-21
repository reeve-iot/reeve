using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal sealed partial class HomeLossWatch(IHostObservers observers, BindingHomes homes, TimeProvider clock, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource stopped = new();
    private Task? running;
    private bool failing;

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var live = await observers.IncarnationsAsync(cancellationToken).ConfigureAwait(false);
            if (live is not null)
            {
                homes.Settle(live);
            }

            if (failing)
            {
                failing = false;
                LogRecovered(logger);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (!failing)
            {
                failing = true;
                LogUnreadable(logger, exception.Message);
            }
        }
    }

    public void Start()
    {
        if (running is not null)
        {
            return;
        }

        var timer = new PeriodicTimer(HostRegistryTimings.RegisterInterval, clock);
        running = Task.Run(() => RunAsync(timer, stopped.Token), CancellationToken.None);
    }

    public void Dispose()
    {
        stopped.Cancel();
        stopped.Dispose();
    }

    private async Task RunAsync(PeriodicTimer periodic, CancellationToken cancellationToken)
    {
        using var timer = periodic;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SettleAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool cannot read the live backend replicas from its registry, so it keeps every home as it was: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool reads the live backend replicas from its registry again.")]
    private static partial void LogRecovered(ILogger logger);
}
