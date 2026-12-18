using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal sealed class HomeLossWatch(IHostObservers observers, BindingHomes homes, TimeProvider clock) : IDisposable
{
    private readonly CancellationTokenSource stopped = new();
    private Task? running;

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        try
        {
            homes.Settle((await observers.LiveAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
        }
    }

    public void Start() => running ??= Task.Run(() => RunAsync(stopped.Token), CancellationToken.None);

    public void Dispose()
    {
        stopped.Cancel();
        stopped.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(HostRegistryTimings.RegisterInterval, clock);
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
}
